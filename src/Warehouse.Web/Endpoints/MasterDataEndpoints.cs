using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Warehouse.Web.Contracts;
using Warehouse.Web.Data;
using Warehouse.Web.Domain;
using Warehouse.Web.Security;
using Warehouse.Web.Services;

namespace Warehouse.Web.Endpoints;

public static class MasterDataEndpoints
{
    private static readonly HashSet<string> ValidOrganizationRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Administrator", "WarehouseAdmin", "InventoryManager", "Operator", "Auditor", "Viewer"
    };

    private static readonly HashSet<string> ValidWarehouseRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "WarehouseAdmin", "InventoryManager", "Operator", "Auditor", "Viewer"
    };

    public static void MapMasterDataEndpoints(this IEndpointRouteBuilder app)
    {
        // All endpoints in this group require an authenticated caller.
        // P00 public routes (/health/live, /health/ready, /api/v1/platform)
        // are mapped directly on `app` with .AllowAnonymous() and are NOT
        // part of this group.
        var group = app.MapGroup("/api/v1").RequireAuthorization();

        // -------------------------------------------------------------
        // Platform Users
        // NOTE: User creation is a privileged administrative operation.
        // The calling user must be an active Administrator in at least one
        // organization. Newly created users do NOT automatically receive
        // any organization memberships, warehouse grants, or elevated roles.
        // -------------------------------------------------------------
        group.MapPost("/users", async (
            CreatePlatformUserRequest req,
            IUserContext userContext,
            WarehouseDbContext db,
            CancellationToken ct) =>
        {
            var caller = await userContext.GetRequiredUserAsync(ct);

            var isAdmin = await db.OrganizationMemberships
                .AnyAsync(m => m.UserId == caller.Id && m.IsActive && m.Role == "Administrator", ct);
            if (!isAdmin)
            {
                throw new ScopeSecurityException("User creation requires Administrator role in an active organization.", 403, "ROLE_INSUFFICIENT");
            }

            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.DisplayName))
            {
                return Results.BadRequest(new { error = "Username and DisplayName are required." });
            }

            var existing = await db.PlatformUsers.AnyAsync(u => u.Username == req.Username, ct);
            if (existing)
            {
                return Results.Conflict(new { error = $"User with username '{req.Username}' already exists." });
            }

            var user = new PlatformUser
            {
                Id = Guid.NewGuid(),
                Username = req.Username.Trim(),
                DisplayName = req.DisplayName.Trim(),
                Email = req.Email?.Trim(),
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.PlatformUsers.Add(user);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/users/{user.Id}", new PlatformUserDto(
                user.Id, user.Username, user.DisplayName, user.Email, user.IsActive, user.CreatedAtUtc));
        });

        group.MapGet("/users", async (IUserContext userContext, WarehouseDbContext db, CancellationToken ct) =>
        {
            var caller = await userContext.GetRequiredUserAsync(ct);

            var administeredOrgIds = await db.OrganizationMemberships
                .AsNoTracking()
                .Where(m => m.UserId == caller.Id && m.IsActive && m.Role == "Administrator")
                .Select(m => m.OrganizationId)
                .ToListAsync(ct);

            if (administeredOrgIds.Count == 0)
            {
                throw new ScopeSecurityException("Listing users requires Administrator role in an active organization.", 403, "ROLE_INSUFFICIENT");
            }

            var visibleUserIds = await db.OrganizationMemberships
                .AsNoTracking()
                .Where(m => administeredOrgIds.Contains(m.OrganizationId) && m.IsActive)
                .Select(m => m.UserId)
                .Distinct()
                .ToListAsync(ct);

            if (!visibleUserIds.Contains(caller.Id))
            {
                visibleUserIds.Add(caller.Id);
            }

            var users = await db.PlatformUsers
                .AsNoTracking()
                .Where(u => visibleUserIds.Contains(u.Id))
                .OrderBy(u => u.Username)
                .Select(u => new PlatformUserDto(u.Id, u.Username, u.DisplayName, u.Email, u.IsActive, u.CreatedAtUtc))
                .ToListAsync(ct);

            return Results.Ok(users);
        });

        group.MapGet("/users/{id:guid}", async (Guid id, IUserContext userContext, WarehouseDbContext db, CancellationToken ct) =>
        {
            var caller = await userContext.GetRequiredUserAsync(ct);

            if (caller.Id != id)
            {
                var administeredOrgIds = await db.OrganizationMemberships
                    .AsNoTracking()
                    .Where(m => m.UserId == caller.Id && m.IsActive && m.Role == "Administrator")
                    .Select(m => m.OrganizationId)
                    .ToListAsync(ct);

                if (administeredOrgIds.Count == 0)
                {
                    throw new ScopeSecurityException("Access to other users' profiles requires Administrator role.", 403, "ROLE_INSUFFICIENT");
                }

                var isVisible = await db.OrganizationMemberships
                    .AnyAsync(m => administeredOrgIds.Contains(m.OrganizationId) && m.UserId == id && m.IsActive, ct);

                if (!isVisible)
                {
                    throw new ScopeSecurityException("User lookup across unrelated organization boundaries is denied.", 403, "ORGANIZATION_ACCESS_DENIED");
                }
            }

            var user = await db.PlatformUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);
            if (user == null) return Results.NotFound();
            return Results.Ok(new PlatformUserDto(user.Id, user.Username, user.DisplayName, user.Email, user.IsActive, user.CreatedAtUtc));
        });

        // -------------------------------------------------------------
        // Organizations
        // -------------------------------------------------------------
        group.MapPost("/organizations", async (
            CreateOrganizationRequest req,
            WarehouseDbContext db,
            IUserContext userContext,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "Organization Name is required." });
            }

            // Authentication is enforced by the group-level RequireAuthorization().
            // We call GetRequiredUserAsync to obtain the validated, active caller
            // before granting any Administrator membership, ensuring an
            // unauthenticated request can never establish a privileged membership.
            var callingUser = await userContext.GetRequiredUserAsync(ct);

            var org = new Organization
            {
                Id = Guid.NewGuid(),
                Name = req.Name.Trim(),
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            // The creating user becomes Administrator of the new organization.
            // Because callingUser is validated above, this is safe from
            // unauthenticated privilege escalation.
            var membership = new OrganizationMembership
            {
                Id = Guid.NewGuid(),
                OrganizationId = org.Id,
                UserId = callingUser.Id,
                Role = "Administrator",
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.Organizations.Add(org);
            db.OrganizationMemberships.Add(membership);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(org.Id, null, "Organization", org.Id.ToString(), "Create", null, org, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/organizations/{org.Id}", new OrganizationDto(
                org.Id, org.Name, org.IsActive, org.CreatedAtUtc));
        });

        group.MapGet("/organizations", async (
            WarehouseDbContext db,
            IUserContext userContext,
            CancellationToken ct) =>
        {
            var user = await userContext.GetRequiredUserAsync(ct);

            var authorizedOrgIds = await db.OrganizationMemberships
                .AsNoTracking()
                .Where(m => m.UserId == user.Id && m.IsActive)
                .Select(m => m.OrganizationId)
                .ToListAsync(ct);

            var orgs = await db.Organizations
                .AsNoTracking()
                .Where(o => authorizedOrgIds.Contains(o.Id))
                .OrderBy(o => o.Name)
                .Select(o => new OrganizationDto(o.Id, o.Name, o.IsActive, o.CreatedAtUtc))
                .ToListAsync(ct);

            return Results.Ok(orgs);
        });

        group.MapGet("/organizations/{id:guid}", async (
            Guid id,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            await auth.AuthorizeOrganizationAccessAsync(id, null, ct);

            var org = await db.Organizations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct);
            if (org == null) return Results.NotFound();

            return Results.Ok(new OrganizationDto(org.Id, org.Name, org.IsActive, org.CreatedAtUtc));
        });

        // -------------------------------------------------------------
        // Organization Memberships
        // -------------------------------------------------------------
        group.MapPost("/organizations/{orgId:guid}/memberships", async (
            Guid orgId,
            CreateMembershipRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            await auth.AuthorizeOrganizationAccessAsync(orgId, "Administrator", ct);

            var trimmedRole = req.Role.Trim();
            if (!ValidOrganizationRoles.Contains(trimmedRole))
            {
                return Results.BadRequest(new { error = $"Invalid role '{req.Role}'. Allowed organization roles: {string.Join(", ", ValidOrganizationRoles)}." });
            }

            var targetUser = await db.PlatformUsers.FindAsync([req.UserId], ct);
            if (targetUser == null)
            {
                return Results.NotFound(new { error = $"User '{req.UserId}' not found." });
            }

            if (!targetUser.IsActive)
            {
                return Results.BadRequest(new { error = $"User '{targetUser.Username}' is deactivated and cannot be assigned membership." });
            }

            var existing = await db.OrganizationMemberships
                .FirstOrDefaultAsync(m => m.OrganizationId == orgId && m.UserId == req.UserId, ct);

            if (existing != null)
            {
                return Results.Conflict(new { error = "User already has a membership in this organization." });
            }

            var membership = new OrganizationMembership
            {
                Id = Guid.NewGuid(),
                OrganizationId = orgId,
                UserId = req.UserId,
                Role = trimmedRole,
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.OrganizationMemberships.Add(membership);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(orgId, null, "OrganizationMembership", membership.Id.ToString(), "Create", null, membership, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/organizations/{orgId}/memberships/{membership.Id}",
                new OrganizationMembershipDto(membership.Id, membership.OrganizationId, membership.UserId, targetUser.Username, targetUser.DisplayName, membership.Role, membership.IsActive, membership.CreatedAtUtc));
        });

        group.MapGet("/organizations/{orgId:guid}/memberships", async (
            Guid orgId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            await auth.AuthorizeOrganizationAccessAsync(orgId, null, ct);

            var memberships = await db.OrganizationMemberships
                .AsNoTracking()
                .Where(m => m.OrganizationId == orgId)
                .Include(m => m.User)
                .OrderBy(m => m.User!.Username)
                .Select(m => new OrganizationMembershipDto(
                    m.Id, m.OrganizationId, m.UserId, m.User!.Username, m.User.DisplayName, m.Role, m.IsActive, m.CreatedAtUtc))
                .ToListAsync(ct);

            return Results.Ok(memberships);
        });

        group.MapPut("/organizations/{orgId:guid}/memberships/{userId:guid}", async (
            Guid orgId,
            Guid userId,
            UpdateMembershipRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            await auth.AuthorizeOrganizationAccessAsync(orgId, "Administrator", ct);

            var membership = await db.OrganizationMemberships
                .FirstOrDefaultAsync(m => m.OrganizationId == orgId && m.UserId == userId, ct);

            if (membership == null)
            {
                return Results.NotFound(new { error = "Membership not found." });
            }

            var before = new { membership.Role, membership.IsActive };

            if (!string.IsNullOrWhiteSpace(req.Role))
            {
                var trimmedRole = req.Role.Trim();
                if (!ValidOrganizationRoles.Contains(trimmedRole))
                {
                    return Results.BadRequest(new { error = $"Invalid role '{req.Role}'. Allowed organization roles: {string.Join(", ", ValidOrganizationRoles)}." });
                }
                membership.Role = trimmedRole;
            }
            if (req.IsActive.HasValue)
            {
                membership.IsActive = req.IsActive.Value;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct);

            var after = new { membership.Role, membership.IsActive };
            await auditLog.LogChangeAsync(orgId, null, "OrganizationMembership", membership.Id.ToString(), "Update", before, after, null, ct);
            await tx.CommitAsync(ct);

            return Results.Ok(membership);
        });

        // -------------------------------------------------------------
        // Warehouses
        // -------------------------------------------------------------
        group.MapPost("/organizations/{orgId:guid}/warehouses", async (
            Guid orgId,
            CreateWarehouseRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IUserContext userContext,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            await auth.AuthorizeOrganizationAccessAsync(orgId, "Administrator", ct);

            if (string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "Warehouse Code and Name are required." });
            }

            var code = req.Code.Trim();
            var exists = await db.Warehouses.AnyAsync(w => w.OperatingOrganizationId == orgId && w.Code == code, ct);
            if (exists)
            {
                return Results.Conflict(new { error = $"Warehouse code '{code}' already exists in this organization." });
            }

            var warehouse = new global::Warehouse.Web.Domain.Warehouse
            {
                Id = Guid.NewGuid(),
                OperatingOrganizationId = orgId,
                Code = code,
                Name = req.Name.Trim(),
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.Warehouses.Add(warehouse);

            if (userContext.UserId.HasValue)
            {
                var initialGrant = new WarehouseAccessGrant
                {
                    Id = Guid.NewGuid(),
                    WarehouseId = warehouse.Id,
                    UserId = userContext.UserId.Value,
                    GrantedRole = "WarehouseAdmin",
                    IsActive = true,
                    GrantedAtUtc = DateTimeOffset.UtcNow
                };
                db.WarehouseAccessGrants.Add(initialGrant);
            }

            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(orgId, warehouse.Id, "Warehouse", warehouse.Id.ToString(), "Create", null, warehouse, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/warehouses/{warehouse.Id}", new WarehouseDto(
                warehouse.Id, warehouse.OperatingOrganizationId, warehouse.Code, warehouse.Name, warehouse.IsActive, warehouse.CreatedAtUtc));
        });

        group.MapGet("/organizations/{orgId:guid}/warehouses", async (
            Guid orgId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IUserContext userContext,
            CancellationToken ct) =>
        {
            var membership = await auth.AuthorizeOrganizationAccessAsync(orgId, null, ct);
            var user = await userContext.GetRequiredUserAsync(ct);

            // Admins see all warehouses in the organization; others see warehouses where they have explicit grants
            IQueryable<global::Warehouse.Web.Domain.Warehouse> query = db.Warehouses
                .AsNoTracking()
                .Where(w => w.OperatingOrganizationId == orgId);

            if (!membership.Role.Equals("Administrator", StringComparison.OrdinalIgnoreCase))
            {
                var grantedWarehouseIds = db.WarehouseAccessGrants
                    .Where(g => g.UserId == user.Id && g.IsActive && (!g.ExpiresAtUtc.HasValue || g.ExpiresAtUtc > DateTimeOffset.UtcNow))
                    .Select(g => g.WarehouseId);

                query = query.Where(w => grantedWarehouseIds.Contains(w.Id));
            }

            var warehouses = await query
                .OrderBy(w => w.Code)
                .Select(w => new WarehouseDto(w.Id, w.OperatingOrganizationId, w.Code, w.Name, w.IsActive, w.CreatedAtUtc))
                .ToListAsync(ct);

            return Results.Ok(warehouses);
        });

        group.MapGet("/warehouses/{id:guid}", async (
            Guid id,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            var (warehouse, _) = await auth.AuthorizeWarehouseAccessAsync(id, null, ct);
            return Results.Ok(new WarehouseDto(warehouse.Id, warehouse.OperatingOrganizationId, warehouse.Code, warehouse.Name, warehouse.IsActive, warehouse.CreatedAtUtc));
        });

        // -------------------------------------------------------------
        // Warehouse Access Grants
        // -------------------------------------------------------------
        group.MapPost("/warehouses/{warehouseId:guid}/grants", async (
            Guid warehouseId,
            CreateWarehouseAccessGrantRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var warehouse = await db.Warehouses.FindAsync([warehouseId], ct);
            if (warehouse == null) return Results.NotFound(new { error = "Warehouse not found." });

            // Only organization administrator can issue warehouse access grants
            await auth.AuthorizeOrganizationAccessAsync(warehouse.OperatingOrganizationId, "Administrator", ct);

            var trimmedRole = req.GrantedRole.Trim();
            if (!ValidWarehouseRoles.Contains(trimmedRole))
            {
                return Results.BadRequest(new { error = $"Invalid warehouse role '{req.GrantedRole}'. Allowed warehouse roles: {string.Join(", ", ValidWarehouseRoles)}." });
            }

            var targetUser = await db.PlatformUsers.FindAsync([req.UserId], ct);
            if (targetUser == null) return Results.NotFound(new { error = "User not found." });

            if (!targetUser.IsActive)
            {
                return Results.BadRequest(new { error = $"User '{targetUser.Username}' is deactivated and cannot receive a warehouse grant." });
            }

            // Target user must hold an active membership in the warehouse operating organization
            var hasOrgMembership = await db.OrganizationMemberships
                .AnyAsync(m => m.OrganizationId == warehouse.OperatingOrganizationId && m.UserId == req.UserId && m.IsActive, ct);
            if (!hasOrgMembership)
            {
                return Results.BadRequest(new { error = $"Target user must have an active membership in operating organization '{warehouse.OperatingOrganizationId}' before receiving a warehouse grant." });
            }

            var existing = await db.WarehouseAccessGrants
                .FirstOrDefaultAsync(g => g.WarehouseId == warehouseId && g.UserId == req.UserId, ct);

            if (existing != null)
            {
                return Results.Conflict(new { error = "User already has an access grant for this warehouse." });
            }

            var grant = new WarehouseAccessGrant
            {
                Id = Guid.NewGuid(),
                WarehouseId = warehouseId,
                UserId = req.UserId,
                GrantedRole = trimmedRole,
                IsActive = true,
                GrantedAtUtc = DateTimeOffset.UtcNow,
                ExpiresAtUtc = req.ExpiresAtUtc
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.WarehouseAccessGrants.Add(grant);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(warehouse.OperatingOrganizationId, warehouseId, "WarehouseAccessGrant", grant.Id.ToString(), "Create", null, grant, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/warehouses/{warehouseId}/grants/{grant.Id}", new WarehouseAccessGrantDto(
                grant.Id, grant.WarehouseId, grant.UserId, targetUser.Username, targetUser.DisplayName, grant.GrantedRole, grant.IsActive, grant.GrantedAtUtc, grant.ExpiresAtUtc));
        });

        group.MapGet("/warehouses/{warehouseId:guid}/grants", async (
            Guid warehouseId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            var (warehouse, _) = await auth.AuthorizeWarehouseAccessAsync(warehouseId, "WarehouseAdmin", ct);

            var grants = await db.WarehouseAccessGrants
                .AsNoTracking()
                .Where(g => g.WarehouseId == warehouseId)
                .Include(g => g.User)
                .OrderBy(g => g.User!.Username)
                .Select(g => new WarehouseAccessGrantDto(
                    g.Id, g.WarehouseId, g.UserId, g.User!.Username, g.User.DisplayName, g.GrantedRole, g.IsActive, g.GrantedAtUtc, g.ExpiresAtUtc))
                .ToListAsync(ct);

            return Results.Ok(grants);
        });

        group.MapDelete("/warehouses/{warehouseId:guid}/grants/{userId:guid}", async (
            Guid warehouseId,
            Guid userId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var warehouse = await db.Warehouses.FindAsync([warehouseId], ct);
            if (warehouse == null) return Results.NotFound(new { error = "Warehouse not found." });

            await auth.AuthorizeOrganizationAccessAsync(warehouse.OperatingOrganizationId, "Administrator", ct);

            var grant = await db.WarehouseAccessGrants
                .FirstOrDefaultAsync(g => g.WarehouseId == warehouseId && g.UserId == userId, ct);

            if (grant == null) return Results.NotFound(new { error = "Grant not found." });

            var before = new { grant.IsActive, grant.GrantedRole };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            grant.IsActive = false; // Soft-revocation preserves historical trace
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(warehouse.OperatingOrganizationId, warehouseId, "WarehouseAccessGrant", grant.Id.ToString(), "Revoke", before, new { grant.IsActive }, "Grant revoked", ct);
            await tx.CommitAsync(ct);

            return Results.NoContent();
        });

        // -------------------------------------------------------------
        // Warehouse Zones
        // -------------------------------------------------------------
        group.MapPost("/warehouses/{warehouseId:guid}/zones", async (
            Guid warehouseId,
            CreateZoneRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var (warehouse, _) = await auth.AuthorizeWarehouseAccessAsync(warehouseId, "WarehouseAdmin", ct);

            if (string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "Code and Name are required." });
            }

            var code = req.Code.Trim();
            var exists = await db.WarehouseZones.AnyAsync(z => z.WarehouseId == warehouseId && z.Code == code, ct);
            if (exists)
            {
                return Results.Conflict(new { error = $"Zone code '{code}' already exists in warehouse '{warehouse.Code}'." });
            }

            var zone = new WarehouseZone
            {
                Id = Guid.NewGuid(),
                WarehouseId = warehouseId,
                Code = code,
                Name = req.Name.Trim(),
                ZoneType = req.ZoneType.Trim(),
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.WarehouseZones.Add(zone);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(warehouse.OperatingOrganizationId, warehouseId, "WarehouseZone", zone.Id.ToString(), "Create", null, zone, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/warehouses/{warehouseId}/zones/{zone.Id}", new WarehouseZoneDto(
                zone.Id, zone.WarehouseId, zone.Code, zone.Name, zone.ZoneType, zone.IsActive, zone.CreatedAtUtc));
        });

        group.MapGet("/warehouses/{warehouseId:guid}/zones", async (
            Guid warehouseId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            await auth.AuthorizeWarehouseAccessAsync(warehouseId, null, ct);

            var zones = await db.WarehouseZones
                .AsNoTracking()
                .Where(z => z.WarehouseId == warehouseId)
                .OrderBy(z => z.Code)
                .Select(z => new WarehouseZoneDto(z.Id, z.WarehouseId, z.Code, z.Name, z.ZoneType, z.IsActive, z.CreatedAtUtc))
                .ToListAsync(ct);

            return Results.Ok(zones);
        });

        // -------------------------------------------------------------
        // Warehouse Bins (Locations)
        // -------------------------------------------------------------
        group.MapPost("/warehouses/{warehouseId:guid}/bins", async (
            Guid warehouseId,
            CreateBinRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var (warehouse, _) = await auth.AuthorizeWarehouseAccessAsync(warehouseId, "WarehouseAdmin", ct);

            if (string.IsNullOrWhiteSpace(req.Code))
            {
                return Results.BadRequest(new { error = "Bin Code is required." });
            }

            var code = req.Code.Trim();
            var exists = await db.WarehouseBins.AnyAsync(b => b.WarehouseId == warehouseId && b.Code == code, ct);
            if (exists)
            {
                return Results.Conflict(new { error = $"Bin '{code}' already exists in warehouse '{warehouse.Code}'." });
            }

            if (req.ZoneId.HasValue)
            {
                var zoneExists = await db.WarehouseZones.AnyAsync(z => z.Id == req.ZoneId.Value && z.WarehouseId == warehouseId, ct);
                if (!zoneExists) return Results.NotFound(new { error = "Zone not found in this warehouse." });
            }

            var bin = new WarehouseBin
            {
                Id = Guid.NewGuid(),
                WarehouseId = warehouseId,
                ZoneId = req.ZoneId,
                Code = code,
                Aisle = req.Aisle?.Trim(),
                Rack = req.Rack?.Trim(),
                Shelf = req.Shelf?.Trim(),
                Position = req.Position?.Trim(),
                BinType = req.BinType?.Trim() ?? "Standard",
                CapacityMaxVolume = req.CapacityMaxVolume,
                CapacityMaxWeight = req.CapacityMaxWeight,
                IsActive = true,
                IsLocked = false,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.WarehouseBins.Add(bin);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(warehouse.OperatingOrganizationId, warehouseId, "WarehouseBin", bin.Id.ToString(), "Create", null, bin, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/warehouses/{warehouseId}/bins/{bin.Id}", new WarehouseBinDto(
                bin.Id, bin.WarehouseId, bin.ZoneId, null, bin.Code, bin.Aisle, bin.Rack, bin.Shelf, bin.Position, bin.BinType, bin.CapacityMaxVolume, bin.CapacityMaxWeight, bin.IsActive, bin.IsLocked, bin.CreatedAtUtc));
        });

        group.MapGet("/warehouses/{warehouseId:guid}/bins", async (
            Guid warehouseId,
            [FromQuery] Guid? zoneId,
            [FromQuery] string? binType,
            [FromQuery] bool? isActive,
            [FromQuery] bool? isLocked,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            await auth.AuthorizeWarehouseAccessAsync(warehouseId, null, ct);

            var query = db.WarehouseBins
                .AsNoTracking()
                .Where(b => b.WarehouseId == warehouseId);

            if (zoneId.HasValue) query = query.Where(b => b.ZoneId == zoneId.Value);
            if (!string.IsNullOrWhiteSpace(binType)) query = query.Where(b => b.BinType == binType);
            if (isActive.HasValue) query = query.Where(b => b.IsActive == isActive.Value);
            if (isLocked.HasValue) query = query.Where(b => b.IsLocked == isLocked.Value);

            var bins = await query
                .Include(b => b.Zone)
                .OrderBy(b => b.Code)
                .Select(b => new WarehouseBinDto(
                    b.Id, b.WarehouseId, b.ZoneId, b.Zone != null ? b.Zone.Code : null, b.Code, b.Aisle, b.Rack, b.Shelf, b.Position, b.BinType, b.CapacityMaxVolume, b.CapacityMaxWeight, b.IsActive, b.IsLocked, b.CreatedAtUtc))
                .ToListAsync(ct);

            return Results.Ok(bins);
        });

        group.MapGet("/warehouses/{warehouseId:guid}/bins/{binId:guid}", async (
            Guid warehouseId,
            Guid binId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            await auth.AuthorizeWarehouseAccessAsync(warehouseId, null, ct);

            var bin = await db.WarehouseBins
                .AsNoTracking()
                .Include(b => b.Zone)
                .FirstOrDefaultAsync(b => b.Id == binId && b.WarehouseId == warehouseId, ct);

            if (bin == null) return Results.NotFound();

            return Results.Ok(new WarehouseBinDto(
                bin.Id, bin.WarehouseId, bin.ZoneId, bin.Zone?.Code, bin.Code, bin.Aisle, bin.Rack, bin.Shelf, bin.Position, bin.BinType, bin.CapacityMaxVolume, bin.CapacityMaxWeight, bin.IsActive, bin.IsLocked, bin.CreatedAtUtc));
        });

        group.MapPut("/warehouses/{warehouseId:guid}/bins/{binId:guid}", async (
            Guid warehouseId,
            Guid binId,
            UpdateBinRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var (warehouse, _) = await auth.AuthorizeWarehouseAccessAsync(warehouseId, "WarehouseAdmin", ct);

            var bin = await db.WarehouseBins.FirstOrDefaultAsync(b => b.Id == binId && b.WarehouseId == warehouseId, ct);
            if (bin == null) return Results.NotFound();

            var before = new
            {
                bin.Aisle, bin.Rack, bin.Shelf, bin.Position, bin.BinType,
                bin.CapacityMaxVolume, bin.CapacityMaxWeight, bin.IsActive, bin.IsLocked
            };

            if (req.Aisle != null) bin.Aisle = req.Aisle;
            if (req.Rack != null) bin.Rack = req.Rack;
            if (req.Shelf != null) bin.Shelf = req.Shelf;
            if (req.Position != null) bin.Position = req.Position;
            if (!string.IsNullOrWhiteSpace(req.BinType)) bin.BinType = req.BinType;
            if (req.CapacityMaxVolume.HasValue) bin.CapacityMaxVolume = req.CapacityMaxVolume;
            if (req.CapacityMaxWeight.HasValue) bin.CapacityMaxWeight = req.CapacityMaxWeight;
            if (req.IsActive.HasValue) bin.IsActive = req.IsActive.Value;
            if (req.IsLocked.HasValue) bin.IsLocked = req.IsLocked.Value;

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct);

            var after = new
            {
                bin.Aisle, bin.Rack, bin.Shelf, bin.Position, bin.BinType,
                bin.CapacityMaxVolume, bin.CapacityMaxWeight, bin.IsActive, bin.IsLocked
            };

            await auditLog.LogChangeAsync(warehouse.OperatingOrganizationId, warehouseId, "WarehouseBin", bin.Id.ToString(), "Update", before, after, req.Reason, ct);
            await tx.CommitAsync(ct);

            return Results.Ok(new WarehouseBinDto(
                bin.Id, bin.WarehouseId, bin.ZoneId, null, bin.Code, bin.Aisle, bin.Rack, bin.Shelf, bin.Position, bin.BinType, bin.CapacityMaxVolume, bin.CapacityMaxWeight, bin.IsActive, bin.IsLocked, bin.CreatedAtUtc));
        });

        // -------------------------------------------------------------
        // Inventory Owners
        // -------------------------------------------------------------
        group.MapPost("/organizations/{orgId:guid}/inventory-owners", async (
            Guid orgId,
            CreateInventoryOwnerRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            await auth.AuthorizeOrganizationAccessAsync(orgId, "Administrator", ct);

            if (string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "Code and Name are required." });
            }

            var code = req.Code.Trim();
            var exists = await db.InventoryOwners.AnyAsync(o => o.OrganizationId == orgId && o.Code == code, ct);
            if (exists)
            {
                return Results.Conflict(new { error = $"Inventory owner with code '{code}' already exists in this organization." });
            }

            var owner = new InventoryOwner
            {
                Id = Guid.NewGuid(),
                OrganizationId = orgId,
                Code = code,
                Name = req.Name.Trim(),
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.InventoryOwners.Add(owner);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(orgId, null, "InventoryOwner", owner.Id.ToString(), "Create", null, owner, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/inventory-owners/{owner.Id}", new InventoryOwnerDto(
                owner.Id, owner.OrganizationId, owner.Code, owner.Name, owner.IsActive, owner.CreatedAtUtc));
        });

        group.MapGet("/organizations/{orgId:guid}/inventory-owners", async (
            Guid orgId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            await auth.AuthorizeOrganizationAccessAsync(orgId, null, ct);

            var owners = await db.InventoryOwners
                .AsNoTracking()
                .Where(o => o.OrganizationId == orgId)
                .OrderBy(o => o.Code)
                .Select(o => new InventoryOwnerDto(o.Id, o.OrganizationId, o.Code, o.Name, o.IsActive, o.CreatedAtUtc))
                .ToListAsync(ct);

            return Results.Ok(owners);
        });

        group.MapGet("/inventory-owners/{id:guid}", async (
            Guid id,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            var owner = await auth.AuthorizeInventoryOwnerAccessAsync(id, ct);
            return Results.Ok(new InventoryOwnerDto(owner.Id, owner.OrganizationId, owner.Code, owner.Name, owner.IsActive, owner.CreatedAtUtc));
        });

        group.MapPost("/inventory-owners/{ownerId:guid}/warehouse-assignments", async (
            Guid ownerId,
            AssignOwnerWarehouseRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var owner = await auth.AuthorizeInventoryOwnerAccessAsync(ownerId, ct);
            var (warehouse, _) = await auth.AuthorizeWarehouseAccessAsync(req.WarehouseId, "WarehouseAdmin", ct);

            var exists = await db.InventoryOwnerWarehouseAssignments
                .FirstOrDefaultAsync(a => a.InventoryOwnerId == ownerId && a.WarehouseId == req.WarehouseId, ct);

            await using var tx = await db.Database.BeginTransactionAsync(ct);

            if (exists != null)
            {
                if (exists.IsActive)
                {
                    return Results.Conflict(new { error = "Inventory owner is already assigned to this warehouse." });
                }
                exists.IsActive = true;
                await db.SaveChangesAsync(ct);

                await auditLog.LogChangeAsync(owner.OrganizationId, req.WarehouseId, "InventoryOwnerWarehouseAssignment", exists.Id.ToString(), "Update", new { IsActive = false }, new { IsActive = true }, "Reactivated assignment", ct);
                await tx.CommitAsync(ct);

                return Results.Ok(new InventoryOwnerWarehouseAssignmentDto(exists.Id, exists.InventoryOwnerId, exists.WarehouseId, warehouse.Code, exists.IsActive, exists.CreatedAtUtc));
            }

            var assignment = new InventoryOwnerWarehouseAssignment
            {
                Id = Guid.NewGuid(),
                InventoryOwnerId = ownerId,
                WarehouseId = req.WarehouseId,
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            db.InventoryOwnerWarehouseAssignments.Add(assignment);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(owner.OrganizationId, req.WarehouseId, "InventoryOwnerWarehouseAssignment", assignment.Id.ToString(), "Create", null, assignment, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/inventory-owners/{ownerId}/warehouse-assignments/{assignment.Id}",
                new InventoryOwnerWarehouseAssignmentDto(assignment.Id, assignment.InventoryOwnerId, assignment.WarehouseId, warehouse.Code, assignment.IsActive, assignment.CreatedAtUtc));
        });

        group.MapGet("/inventory-owners/{ownerId:guid}/warehouse-assignments", async (
            Guid ownerId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            await auth.AuthorizeInventoryOwnerAccessAsync(ownerId, ct);

            var assignments = await db.InventoryOwnerWarehouseAssignments
                .AsNoTracking()
                .Where(a => a.InventoryOwnerId == ownerId)
                .Include(a => a.Warehouse)
                .OrderBy(a => a.Warehouse!.Code)
                .Select(a => new InventoryOwnerWarehouseAssignmentDto(a.Id, a.InventoryOwnerId, a.WarehouseId, a.Warehouse!.Code, a.IsActive, a.CreatedAtUtc))
                .ToListAsync(ct);

            return Results.Ok(assignments);
        });

        // -------------------------------------------------------------
        // Item Master
        // -------------------------------------------------------------
        group.MapPost("/inventory-owners/{ownerId:guid}/items", async (
            Guid ownerId,
            CreateItemRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var owner = await auth.AuthorizeInventoryOwnerAccessAsync(ownerId, ct);

            if (string.IsNullOrWhiteSpace(req.Sku) || string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.BaseUom))
            {
                return Results.BadRequest(new { error = "Sku, Name, and BaseUom are required." });
            }

            if (req.ShelfLifeDays.HasValue && req.ShelfLifeDays.Value < 0)
            {
                return Results.BadRequest(new { error = "Shelf life days cannot be negative." });
            }

            var sku = req.Sku.Trim();
            var exists = await db.Items.AnyAsync(i => i.InventoryOwnerId == ownerId && i.Sku == sku, ct);
            if (exists)
            {
                return Results.Conflict(new { error = $"SKU '{sku}' already exists under inventory owner '{owner.Code}'." });
            }

            var item = new Item
            {
                Id = Guid.NewGuid(),
                InventoryOwnerId = ownerId,
                Sku = sku,
                Name = req.Name.Trim(),
                Description = req.Description?.Trim(),
                BaseUom = req.BaseUom.Trim(),
                LotTrackingPolicy = req.LotTrackingPolicy?.Trim() ?? "None",
                SerialTrackingPolicy = req.SerialTrackingPolicy?.Trim() ?? "None",
                ExpiryTrackingPolicy = req.ExpiryTrackingPolicy?.Trim() ?? "None",
                ShelfLifeDays = req.ShelfLifeDays,
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.Items.Add(item);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(owner.OrganizationId, null, "Item", item.Id.ToString(), "Create", null, item, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/inventory-owners/{ownerId}/items/{item.Id}", new ItemDto(
                item.Id, item.InventoryOwnerId, item.Sku, item.Name, item.Description, item.BaseUom,
                item.LotTrackingPolicy, item.SerialTrackingPolicy, item.ExpiryTrackingPolicy, item.ShelfLifeDays,
                item.IsActive, item.CreatedAtUtc, item.UpdatedAtUtc, [], []));
        });

        group.MapGet("/inventory-owners/{ownerId:guid}/items", async (
            Guid ownerId,
            [FromQuery] string? search,
            [FromQuery] bool? isActive,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            await auth.AuthorizeInventoryOwnerAccessAsync(ownerId, ct);

            int pageNumber = page.GetValueOrDefault(1) <= 0 ? 1 : page.GetValueOrDefault(1);
            int pageSizeValue = pageSize.GetValueOrDefault(50) <= 0 ? 50 : Math.Min(pageSize.GetValueOrDefault(50), 200);

            var query = db.Items
                .AsNoTracking()
                .Where(i => i.InventoryOwnerId == ownerId);

            if (!string.IsNullOrWhiteSpace(search))
            {
                query = query.Where(i => i.Sku.Contains(search) || i.Name.Contains(search));
            }

            if (isActive.HasValue)
            {
                query = query.Where(i => i.IsActive == isActive.Value);
            }

            var totalCount = await query.CountAsync(ct);

            var items = await query
                .OrderBy(i => i.Sku)
                .Skip((pageNumber - 1) * pageSizeValue)
                .Take(pageSizeValue)
                .Include(i => i.UomConversions)
                .Include(i => i.Identifiers)
                .Select(i => new ItemDto(
                    i.Id, i.InventoryOwnerId, i.Sku, i.Name, i.Description, i.BaseUom,
                    i.LotTrackingPolicy, i.SerialTrackingPolicy, i.ExpiryTrackingPolicy, i.ShelfLifeDays,
                    i.IsActive, i.CreatedAtUtc, i.UpdatedAtUtc,
                    i.UomConversions.Select(c => new ItemUomConversionDto(c.Id, c.ItemId, c.FromUom, c.ToUom, c.Multiplier, c.IsActive, c.CreatedAtUtc)).ToList(),
                    i.Identifiers.Select(d => new ItemIdentifierDto(d.Id, d.ItemId, d.IdentifierType, d.Value, d.Uom, d.IsActive, d.CreatedAtUtc)).ToList()))
                .ToListAsync(ct);

            return Results.Ok(new PagedResult<ItemDto>(items, totalCount, pageNumber, pageSizeValue));
        });

        group.MapGet("/inventory-owners/{ownerId:guid}/items/{itemId:guid}", async (
            Guid ownerId,
            Guid itemId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            await auth.AuthorizeInventoryOwnerAccessAsync(ownerId, ct);

            var item = await db.Items
                .AsNoTracking()
                .Include(i => i.UomConversions)
                .Include(i => i.Identifiers)
                .FirstOrDefaultAsync(i => i.Id == itemId && i.InventoryOwnerId == ownerId, ct);

            if (item == null) return Results.NotFound();

            return Results.Ok(new ItemDto(
                item.Id, item.InventoryOwnerId, item.Sku, item.Name, item.Description, item.BaseUom,
                item.LotTrackingPolicy, item.SerialTrackingPolicy, item.ExpiryTrackingPolicy, item.ShelfLifeDays,
                item.IsActive, item.CreatedAtUtc, item.UpdatedAtUtc,
                item.UomConversions.Select(c => new ItemUomConversionDto(c.Id, c.ItemId, c.FromUom, c.ToUom, c.Multiplier, c.IsActive, c.CreatedAtUtc)).ToList(),
                item.Identifiers.Select(d => new ItemIdentifierDto(d.Id, d.ItemId, d.IdentifierType, d.Value, d.Uom, d.IsActive, d.CreatedAtUtc)).ToList()));
        });

        group.MapPut("/inventory-owners/{ownerId:guid}/items/{itemId:guid}", async (
            Guid ownerId,
            Guid itemId,
            UpdateItemRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var owner = await auth.AuthorizeInventoryOwnerAccessAsync(ownerId, ct);

            var item = await db.Items.FirstOrDefaultAsync(i => i.Id == itemId && i.InventoryOwnerId == ownerId, ct);
            if (item == null) return Results.NotFound();

            if (req.ShelfLifeDays.HasValue && req.ShelfLifeDays.Value < 0)
            {
                return Results.BadRequest(new { error = "Shelf life days cannot be negative." });
            }

            var before = new
            {
                item.Name, item.Description, item.LotTrackingPolicy,
                item.SerialTrackingPolicy, item.ExpiryTrackingPolicy,
                item.ShelfLifeDays, item.IsActive
            };

            if (!string.IsNullOrWhiteSpace(req.Name)) item.Name = req.Name.Trim();
            if (req.Description != null) item.Description = req.Description.Trim();
            if (!string.IsNullOrWhiteSpace(req.LotTrackingPolicy)) item.LotTrackingPolicy = req.LotTrackingPolicy.Trim();
            if (!string.IsNullOrWhiteSpace(req.SerialTrackingPolicy)) item.SerialTrackingPolicy = req.SerialTrackingPolicy.Trim();
            if (!string.IsNullOrWhiteSpace(req.ExpiryTrackingPolicy)) item.ExpiryTrackingPolicy = req.ExpiryTrackingPolicy.Trim();
            if (req.ShelfLifeDays.HasValue) item.ShelfLifeDays = req.ShelfLifeDays.Value;
            if (req.IsActive.HasValue) item.IsActive = req.IsActive.Value;
            item.UpdatedAtUtc = DateTimeOffset.UtcNow;

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct);

            var after = new
            {
                item.Name, item.Description, item.LotTrackingPolicy,
                item.SerialTrackingPolicy, item.ExpiryTrackingPolicy,
                item.ShelfLifeDays, item.IsActive
            };

            await auditLog.LogChangeAsync(owner.OrganizationId, null, "Item", item.Id.ToString(), "Update", before, after, req.Reason, ct);
            await tx.CommitAsync(ct);

            return Results.Ok(new ItemDto(
                item.Id, item.InventoryOwnerId, item.Sku, item.Name, item.Description, item.BaseUom,
                item.LotTrackingPolicy, item.SerialTrackingPolicy, item.ExpiryTrackingPolicy, item.ShelfLifeDays,
                item.IsActive, item.CreatedAtUtc, item.UpdatedAtUtc, [], []));
        });

        // -------------------------------------------------------------
        // UOM Conversions
        // -------------------------------------------------------------
        group.MapPost("/items/{itemId:guid}/conversions", async (
            Guid itemId,
            CreateItemUomConversionRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var item = await db.Items.Include(i => i.InventoryOwner).FirstOrDefaultAsync(i => i.Id == itemId, ct);
            if (item == null) return Results.NotFound(new { error = "Item not found." });

            await auth.AuthorizeInventoryOwnerAccessAsync(item.InventoryOwnerId, ct);

            if (string.IsNullOrWhiteSpace(req.FromUom) || string.IsNullOrWhiteSpace(req.ToUom))
            {
                return Results.BadRequest(new { error = "FromUom and ToUom are required." });
            }

            var fromUom = req.FromUom.Trim();
            var toUom = req.ToUom.Trim();

            if (string.Equals(fromUom, toUom, StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = "FromUom and ToUom cannot be the same unit." });
            }

            if (req.Multiplier <= 0)
            {
                return Results.BadRequest(new { error = "Multiplier must be greater than zero." });
            }

            var exists = await db.ItemUomConversions.AnyAsync(c => c.ItemId == itemId && c.FromUom == fromUom && c.ToUom == toUom, ct);
            if (exists)
            {
                return Results.Conflict(new { error = $"Conversion from '{fromUom}' to '{toUom}' already exists." });
            }

            var conv = new ItemUomConversion
            {
                Id = Guid.NewGuid(),
                ItemId = itemId,
                FromUom = fromUom,
                ToUom = toUom,
                Multiplier = req.Multiplier,
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.ItemUomConversions.Add(conv);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(item.InventoryOwner!.OrganizationId, null, "ItemUomConversion", conv.Id.ToString(), "Create", null, conv, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/items/{itemId}/conversions/{conv.Id}", new ItemUomConversionDto(
                conv.Id, conv.ItemId, conv.FromUom, conv.ToUom, conv.Multiplier, conv.IsActive, conv.CreatedAtUtc));
        });

        group.MapGet("/items/{itemId:guid}/conversions", async (
            Guid itemId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            var item = await db.Items.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
            if (item == null) return Results.NotFound();

            await auth.AuthorizeInventoryOwnerAccessAsync(item.InventoryOwnerId, ct);

            var convs = await db.ItemUomConversions
                .AsNoTracking()
                .Where(c => c.ItemId == itemId)
                .OrderBy(c => c.FromUom)
                .Select(c => new ItemUomConversionDto(c.Id, c.ItemId, c.FromUom, c.ToUom, c.Multiplier, c.IsActive, c.CreatedAtUtc))
                .ToListAsync(ct);

            return Results.Ok(convs);
        });

        group.MapPost("/items/{itemId:guid}/convert", async (
            Guid itemId,
            ConvertQuantityRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IUomConversionService uomConverter,
            CancellationToken ct) =>
        {
            var item = await db.Items
                .AsNoTracking()
                .Include(i => i.UomConversions)
                .FirstOrDefaultAsync(i => i.Id == itemId, ct);

            if (item == null) return Results.NotFound();

            await auth.AuthorizeInventoryOwnerAccessAsync(item.InventoryOwnerId, ct);

            try
            {
                var converted = uomConverter.ConvertQuantity(req.Quantity, req.FromUom, req.ToUom, item.BaseUom, item.UomConversions);
                return Results.Ok(new ConvertQuantityResponse(req.Quantity, req.FromUom, converted, req.ToUom));
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // -------------------------------------------------------------
        // Item Identifiers / Barcodes
        // -------------------------------------------------------------
        group.MapPost("/items/{itemId:guid}/identifiers", async (
            Guid itemId,
            CreateItemIdentifierRequest req,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var item = await db.Items.Include(i => i.InventoryOwner).FirstOrDefaultAsync(i => i.Id == itemId, ct);
            if (item == null) return Results.NotFound(new { error = "Item not found." });

            await auth.AuthorizeInventoryOwnerAccessAsync(item.InventoryOwnerId, ct);

            if (string.IsNullOrWhiteSpace(req.IdentifierType) || string.IsNullOrWhiteSpace(req.Value))
            {
                return Results.BadRequest(new { error = "IdentifierType and Value are required." });
            }

            var idType = req.IdentifierType.Trim();
            var val = req.Value.Trim();

            var exists = await db.ItemIdentifiers.AnyAsync(
                d => d.ItemId == itemId && d.IdentifierType == idType && d.Value == val, ct);
            if (exists)
            {
                return Results.Conflict(new { error = $"Identifier of type '{idType}' with value '{val}' already exists for this item." });
            }

            var identifier = new ItemIdentifier
            {
                Id = Guid.NewGuid(),
                ItemId = itemId,
                IdentifierType = idType,
                Value = val,
                Uom = req.Uom?.Trim(),
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.ItemIdentifiers.Add(identifier);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(item.InventoryOwner!.OrganizationId, null, "ItemIdentifier", identifier.Id.ToString(), "Create", null, identifier, null, ct);
            await tx.CommitAsync(ct);

            return Results.Created($"/api/v1/items/{itemId}/identifiers/{identifier.Id}", new ItemIdentifierDto(
                identifier.Id, identifier.ItemId, identifier.IdentifierType, identifier.Value, identifier.Uom, identifier.IsActive, identifier.CreatedAtUtc));
        });

        group.MapGet("/items/{itemId:guid}/identifiers", async (
            Guid itemId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            var item = await db.Items.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
            if (item == null) return Results.NotFound();

            await auth.AuthorizeInventoryOwnerAccessAsync(item.InventoryOwnerId, ct);

            var list = await db.ItemIdentifiers
                .AsNoTracking()
                .Where(d => d.ItemId == itemId)
                .OrderBy(d => d.IdentifierType)
                .Select(d => new ItemIdentifierDto(d.Id, d.ItemId, d.IdentifierType, d.Value, d.Uom, d.IsActive, d.CreatedAtUtc))
                .ToListAsync(ct);

            return Results.Ok(list);
        });

        group.MapDelete("/items/{itemId:guid}/identifiers/{identifierId:guid}", async (
            Guid itemId,
            Guid identifierId,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            IAuditLogService auditLog,
            CancellationToken ct) =>
        {
            var item = await db.Items.Include(i => i.InventoryOwner).FirstOrDefaultAsync(i => i.Id == itemId, ct);
            if (item == null) return Results.NotFound();

            await auth.AuthorizeInventoryOwnerAccessAsync(item.InventoryOwnerId, ct);

            var idRec = await db.ItemIdentifiers.FirstOrDefaultAsync(d => d.Id == identifierId && d.ItemId == itemId, ct);
            if (idRec == null) return Results.NotFound();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.ItemIdentifiers.Remove(idRec);
            await db.SaveChangesAsync(ct);

            await auditLog.LogChangeAsync(item.InventoryOwner!.OrganizationId, null, "ItemIdentifier", identifierId.ToString(), "Delete", idRec, null, "Removed identifier", ct);
            await tx.CommitAsync(ct);

            return Results.NoContent();
        });

        // -------------------------------------------------------------
        // Master Data Audit Query
        // -------------------------------------------------------------
        group.MapGet("/audit/master-data", async (
            [FromQuery] Guid organizationId,
            [FromQuery] Guid? warehouseId,
            [FromQuery] string? entityType,
            [FromQuery] string? entityId,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            WarehouseDbContext db,
            IScopeAuthorizationService auth,
            CancellationToken ct) =>
        {
            await auth.AuthorizeOrganizationAccessAsync(organizationId, null, ct);

            int pageNumber = page.GetValueOrDefault(1) <= 0 ? 1 : page.GetValueOrDefault(1);
            int pageSizeValue = pageSize.GetValueOrDefault(50) <= 0 ? 50 : Math.Min(pageSize.GetValueOrDefault(50), 200);

            var query = db.MasterDataAuditLogs
                .AsNoTracking()
                .Where(l => l.OrganizationId == organizationId);

            if (warehouseId.HasValue)
            {
                var warehouse = await db.Warehouses
                    .AsNoTracking()
                    .FirstOrDefaultAsync(w => w.Id == warehouseId.Value, ct);

                if (warehouse == null)
                {
                    throw new ScopeSecurityException($"Warehouse '{warehouseId.Value}' not found.", 404, "WAREHOUSE_NOT_FOUND");
                }

                if (!warehouse.IsActive)
                {
                    throw new ScopeSecurityException($"Warehouse '{warehouse.Code}' is inactive.", 403, "WAREHOUSE_INACTIVE");
                }

                if (warehouse.OperatingOrganizationId != organizationId)
                {
                    throw new ScopeSecurityException(
                        $"Warehouse '{warehouseId.Value}' does not belong to organization '{organizationId}'.",
                        400, "WAREHOUSE_ORGANIZATION_MISMATCH");
                }

                await auth.AuthorizeWarehouseAccessAsync(warehouseId.Value, null, ct);
                query = query.Where(l => l.WarehouseId == warehouseId.Value);
            }

            if (!string.IsNullOrWhiteSpace(entityType)) query = query.Where(l => l.EntityType == entityType);
            if (!string.IsNullOrWhiteSpace(entityId)) query = query.Where(l => l.EntityId == entityId);

            var totalCount = await query.CountAsync(ct);

            var logs = await query
                .OrderByDescending(l => l.TimestampUtc)
                .Skip((pageNumber - 1) * pageSizeValue)
                .Take(pageSizeValue)
                .Select(l => new MasterDataAuditLogDto(
                    l.Id, l.OrganizationId, l.WarehouseId, l.EntityType, l.EntityId, l.Action,
                    l.ActorId, l.ActorUsername, l.TimestampUtc, l.ChangeDetailsJson, l.Reason))
                .ToListAsync(ct);

            return Results.Ok(new PagedResult<MasterDataAuditLogDto>(logs, totalCount, pageNumber, pageSizeValue));
        });
    }
}
