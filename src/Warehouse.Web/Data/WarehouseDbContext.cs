using Microsoft.EntityFrameworkCore;
using Warehouse.Web.Domain;

namespace Warehouse.Web.Data;

public sealed class WarehouseDbContext(
    DbContextOptions<WarehouseDbContext> options)
    : DbContext(options)
{
    public DbSet<Organization> Organizations => Set<Organization>();

    public DbSet<global::Warehouse.Web.Domain.Warehouse> Warehouses
        => Set<global::Warehouse.Web.Domain.Warehouse>();

    public DbSet<PlatformUser> PlatformUsers => Set<PlatformUser>();

    public DbSet<OrganizationMembership> OrganizationMemberships => Set<OrganizationMembership>();

    public DbSet<WarehouseAccessGrant> WarehouseAccessGrants => Set<WarehouseAccessGrant>();

    public DbSet<InventoryOwner> InventoryOwners => Set<InventoryOwner>();

    public DbSet<InventoryOwnerWarehouseAssignment> InventoryOwnerWarehouseAssignments
        => Set<InventoryOwnerWarehouseAssignment>();

    public DbSet<WarehouseZone> WarehouseZones => Set<WarehouseZone>();

    public DbSet<WarehouseBin> WarehouseBins => Set<WarehouseBin>();

    public DbSet<Item> Items => Set<Item>();

    public DbSet<ItemUomConversion> ItemUomConversions => Set<ItemUomConversion>();

    public DbSet<ItemIdentifier> ItemIdentifiers => Set<ItemIdentifier>();

    public DbSet<MasterDataAuditLog> MasterDataAuditLogs => Set<MasterDataAuditLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Organization>(entity =>
        {
            entity.ToTable("organizations");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.Name)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");
        });

        modelBuilder.Entity<global::Warehouse.Web.Domain.Warehouse>(entity =>
        {
            entity.ToTable("warehouses");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.Code)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.Name)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.HasOne(x => x.OperatingOrganization)
                .WithMany()
                .HasForeignKey(x => x.OperatingOrganizationId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(x => new
            {
                x.OperatingOrganizationId,
                x.Code
            }).IsUnique();
        });

        modelBuilder.Entity<PlatformUser>(entity =>
        {
            entity.ToTable("platform_users");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.Username)
                .IsRequired()
                .HasMaxLength(100);

            entity.Property(x => x.DisplayName)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(x => x.Email)
                .HasMaxLength(200);

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.HasIndex(x => x.Username)
                .IsUnique();
        });

        modelBuilder.Entity<OrganizationMembership>(entity =>
        {
            entity.ToTable("organization_memberships");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.Role)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.HasOne(x => x.Organization)
                .WithMany()
                .HasForeignKey(x => x.OrganizationId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(x => new
            {
                x.OrganizationId,
                x.UserId
            }).IsUnique();
        });

        modelBuilder.Entity<WarehouseAccessGrant>(entity =>
        {
            entity.ToTable("warehouse_access_grants");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.GrantedRole)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.GrantedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.Property(x => x.ExpiresAtUtc)
                .HasColumnType("timestamp with time zone");

            entity.HasOne(x => x.Warehouse)
                .WithMany()
                .HasForeignKey(x => x.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(x => new
            {
                x.WarehouseId,
                x.UserId
            }).IsUnique();
        });

        modelBuilder.Entity<InventoryOwner>(entity =>
        {
            entity.ToTable("inventory_owners");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.Code)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.Name)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.HasOne(x => x.Organization)
                .WithMany()
                .HasForeignKey(x => x.OrganizationId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(x => new
            {
                x.OrganizationId,
                x.Code
            }).IsUnique();
        });

        modelBuilder.Entity<InventoryOwnerWarehouseAssignment>(entity =>
        {
            entity.ToTable("inventory_owner_warehouse_assignments");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.HasOne(x => x.InventoryOwner)
                .WithMany()
                .HasForeignKey(x => x.InventoryOwnerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(x => x.Warehouse)
                .WithMany()
                .HasForeignKey(x => x.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(x => new
            {
                x.InventoryOwnerId,
                x.WarehouseId
            }).IsUnique();
        });

        modelBuilder.Entity<WarehouseZone>(entity =>
        {
            entity.ToTable("warehouse_zones");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.Code)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.Name)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(x => x.ZoneType)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.HasOne(x => x.Warehouse)
                .WithMany()
                .HasForeignKey(x => x.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(x => new
            {
                x.WarehouseId,
                x.Code
            }).IsUnique();
        });

        modelBuilder.Entity<WarehouseBin>(entity =>
        {
            entity.ToTable("warehouse_bins");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.Code)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.Aisle)
                .HasMaxLength(50);

            entity.Property(x => x.Rack)
                .HasMaxLength(50);

            entity.Property(x => x.Shelf)
                .HasMaxLength(50);

            entity.Property(x => x.Position)
                .HasMaxLength(50);

            entity.Property(x => x.BinType)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.CapacityMaxVolume)
                .HasColumnType("numeric(18,4)");

            entity.Property(x => x.CapacityMaxWeight)
                .HasColumnType("numeric(18,4)");

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.IsLocked)
                .IsRequired()
                .HasDefaultValue(false);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.HasOne(x => x.Warehouse)
                .WithMany()
                .HasForeignKey(x => x.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(x => x.Zone)
                .WithMany()
                .HasForeignKey(x => x.ZoneId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(x => new
            {
                x.WarehouseId,
                x.Code
            }).IsUnique();
        });

        modelBuilder.Entity<Item>(entity =>
        {
            entity.ToTable("items");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.Sku)
                .IsRequired()
                .HasMaxLength(100);

            entity.Property(x => x.Name)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(x => x.Description)
                .HasMaxLength(1000);

            entity.Property(x => x.BaseUom)
                .IsRequired()
                .HasMaxLength(20);

            entity.Property(x => x.LotTrackingPolicy)
                .IsRequired()
                .HasMaxLength(50)
                .HasDefaultValue("None");

            entity.Property(x => x.SerialTrackingPolicy)
                .IsRequired()
                .HasMaxLength(50)
                .HasDefaultValue("None");

            entity.Property(x => x.ExpiryTrackingPolicy)
                .IsRequired()
                .HasMaxLength(50)
                .HasDefaultValue("None");

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.Property(x => x.UpdatedAtUtc)
                .HasColumnType("timestamp with time zone");

            entity.HasOne(x => x.InventoryOwner)
                .WithMany()
                .HasForeignKey(x => x.InventoryOwnerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(x => new
            {
                x.InventoryOwnerId,
                x.Sku
            }).IsUnique();
        });

        modelBuilder.Entity<ItemUomConversion>(entity =>
        {
            entity.ToTable("item_uom_conversions");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.FromUom)
                .IsRequired()
                .HasMaxLength(20);

            entity.Property(x => x.ToUom)
                .IsRequired()
                .HasMaxLength(20);

            entity.Property(x => x.Multiplier)
                .IsRequired()
                .HasColumnType("numeric(18,6)");

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.HasOne(x => x.Item)
                .WithMany(x => x.UomConversions)
                .HasForeignKey(x => x.ItemId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(x => new
            {
                x.ItemId,
                x.FromUom,
                x.ToUom
            }).IsUnique();
        });

        modelBuilder.Entity<ItemIdentifier>(entity =>
        {
            entity.ToTable("item_identifiers");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.IdentifierType)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.Value)
                .IsRequired()
                .HasMaxLength(100);

            entity.Property(x => x.Uom)
                .HasMaxLength(20);

            entity.Property(x => x.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(x => x.CreatedAtUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.HasOne(x => x.Item)
                .WithMany(x => x.Identifiers)
                .HasForeignKey(x => x.ItemId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(x => new
            {
                x.ItemId,
                x.IdentifierType,
                x.Value
            }).IsUnique();
        });

        modelBuilder.Entity<MasterDataAuditLog>(entity =>
        {
            entity.ToTable("master_data_audit_logs");

            entity.HasKey(x => x.Id);

            entity.Property(x => x.EntityType)
                .IsRequired()
                .HasMaxLength(100);

            entity.Property(x => x.EntityId)
                .IsRequired()
                .HasMaxLength(100);

            entity.Property(x => x.Action)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.ActorUsername)
                .IsRequired()
                .HasMaxLength(100);

            entity.Property(x => x.TimestampUtc)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.Property(x => x.ChangeDetailsJson)
                .IsRequired()
                .HasColumnType("text");

            entity.Property(x => x.Reason)
                .HasMaxLength(500);

            entity.HasIndex(x => new
            {
                x.OrganizationId,
                x.EntityType,
                x.EntityId
            });

            entity.HasIndex(x => x.TimestampUtc);
        });
    }
}
