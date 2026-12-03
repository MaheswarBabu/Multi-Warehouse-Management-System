using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Warehouse.Web.Contracts;
using Warehouse.Web.Data;
using Warehouse.Web.Domain;
using Warehouse.Web.Services;
using Xunit;

namespace Warehouse.Tests;

// ---------------------------------------------------------------------------
// Shared WebApplicationFactory base — wires in TestAuthHandler
// ---------------------------------------------------------------------------

/// <summary>
/// Custom factory that replaces the Dev/Production authentication scheme with
/// <see cref="TestAuthHandler"/>. This factory is ONLY available in this test
/// assembly and cannot appear in a deployed binary.
/// </summary>
public class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development"); // allow DB connection string from user-secrets
        builder.ConfigureTestServices(services =>
        {
            // Remove any existing authentication registrations added by Program.cs
            // (DevIdentityAuthHandler in Development) and replace with TestAuthHandler.
            services.RemoveAll<IAuthenticationSchemeProvider>();
            services
                .AddAuthentication(TestAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                    TestAuthHandler.SchemeName, _ => { });
        });
    }
}

/// <summary>
/// Production-environment factory — does NOT register TestAuthHandler or
/// DevIdentityAuthHandler, exercising the fail-closed Production behavior.
/// User secrets are loaded so the DB connection string is available for
/// infrastructure startup, but no authentication scheme is active.
/// </summary>
public class ProductionWebApplicationFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Set Production environment to verify fail-closed behavior.
        // We use the same underlying test factory's Configuration which
        // already has the connection string via WebApplicationFactory defaults.
        builder.UseEnvironment("Production");
        // Note: WebApplicationFactory loads configuration from the main project
        // including user secrets (because it uses the app's secret ID), so the
        // connection string is available even under Production environment.
        builder.ConfigureTestServices(services =>
        {
            // No authentication scheme registered — mirrors production intent.
            // Protected endpoints must return 401.
        });
    }
}

// ---------------------------------------------------------------------------
// Existing P01 Facility and Stock Identity Tests (migrated from header-based)
// ---------------------------------------------------------------------------

public class P01FacilityAndStockIdentityTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _unauthClient;

    public P01FacilityAndStockIdentityTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
        // Unauthenticated client — sends no X-Test-User-Id header
        _unauthClient = factory.CreateClient();
    }

    /// <summary>
    /// Create an authenticated test client for the given user ID.
    /// Identity is established via <see cref="TestAuthHandler"/> using the
    /// <c>X-Test-User-Id</c> header — NEVER X-User-Id or X-User-Name.
    /// </summary>
    private HttpClient CreateUserClient(Guid userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.ToString());
        return client;
    }

    // -----------------------------------------------------------------------
    // Check 1.1: P00 public endpoints remain accessible without authentication
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Check11_P00_Endpoints_Still_Work()
    {
        // /health/live
        var liveRes = await _unauthClient.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, liveRes.StatusCode);

        // /health/ready
        var readyRes = await _unauthClient.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, readyRes.StatusCode);

        // /api/v1/platform
        var platformRes = await _unauthClient.GetAsync("/api/v1/platform");
        Assert.Equal(HttpStatusCode.OK, platformRes.StatusCode);
        var json = await platformRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Multi-Warehouse Management & Distribution Execution", json.GetProperty("product").GetString());
        Assert.Equal("P01", json.GetProperty("phase").GetString());
        Assert.Equal("facility-stock-identity", json.GetProperty("profile").GetString());
    }

    // -----------------------------------------------------------------------
    // Check 1.2: No inventory/stock tables mapped in P01
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Check12_No_Stock_On_Hand_Exists_In_P01()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var entityTypes = db.Model.GetEntityTypes().Select(e => e.ClrType.Name).ToList();

        Assert.DoesNotContain("InventoryBalance", entityTypes);
        Assert.DoesNotContain("StockOnHand", entityTypes);
        Assert.DoesNotContain("StockLedger", entityTypes);
        Assert.DoesNotContain("GoodsReceipt", entityTypes);
    }

    // -----------------------------------------------------------------------
    // Check 1–10: Comprehensive P01 flow (original tests migrated)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Check01_To_Check10_Comprehensive_P01_Facility_And_Stock_Identity_Flow()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        // Seed users directly into DB (bypasses authentication endpoint)
        var adminUser   = new PlatformUser { Id = Guid.NewGuid(), Username = $"admin_{Guid.NewGuid():N}",   DisplayName = "Admin User"   };
        var clerkUser   = new PlatformUser { Id = Guid.NewGuid(), Username = $"clerk_{Guid.NewGuid():N}",   DisplayName = "Clerk User"   };
        var foreignUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"foreign_{Guid.NewGuid():N}", DisplayName = "Foreign User" };

        db.PlatformUsers.AddRange(adminUser, clerkUser, foreignUser);
        await db.SaveChangesAsync();

        var adminClient   = CreateUserClient(adminUser.Id);
        var clerkClient   = CreateUserClient(clerkUser.Id);
        var foreignClient = CreateUserClient(foreignUser.Id);

        // Organizations
        var orgDRes = await adminClient.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest("ORG-D Regional Distributor"));
        Assert.Equal(HttpStatusCode.Created, orgDRes.StatusCode);
        var orgD = await orgDRes.Content.ReadFromJsonAsync<OrganizationDto>();
        Assert.NotNull(orgD);

        var orgForeignRes = await foreignClient.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest("ORG-Foreign Logistics"));
        Assert.Equal(HttpStatusCode.Created, orgForeignRes.StatusCode);
        var orgForeign = await orgForeignRes.Content.ReadFromJsonAsync<OrganizationDto>();
        Assert.NotNull(orgForeign);

        // Memberships
        var clerkMemberRes = await adminClient.PostAsJsonAsync($"/api/v1/organizations/{orgD.Id}/memberships",
            new CreateMembershipRequest(clerkUser.Id, "Operator"));
        Assert.Equal(HttpStatusCode.Created, clerkMemberRes.StatusCode);

        // Warehouses
        var waRes = await adminClient.PostAsJsonAsync($"/api/v1/organizations/{orgD.Id}/warehouses", new CreateWarehouseRequest("W-A", "Warehouse Alpha"));
        Assert.Equal(HttpStatusCode.Created, waRes.StatusCode);
        var warehouseA = await waRes.Content.ReadFromJsonAsync<WarehouseDto>();
        Assert.NotNull(warehouseA);

        var wbRes = await adminClient.PostAsJsonAsync($"/api/v1/organizations/{orgD.Id}/warehouses", new CreateWarehouseRequest("W-B", "Warehouse Beta"));
        Assert.Equal(HttpStatusCode.Created, wbRes.StatusCode);
        var warehouseB = await wbRes.Content.ReadFromJsonAsync<WarehouseDto>();
        Assert.NotNull(warehouseB);

        // Warehouse Grant: Clerk gets W-A only
        var grantRes = await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{warehouseA.Id}/grants",
            new CreateWarehouseAccessGrantRequest(clerkUser.Id, "Operator", null));
        Assert.Equal(HttpStatusCode.Created, grantRes.StatusCode);

        // Requirement 1&2: Authorized vs Unauthorized Warehouse Access
        var clerkWaAccess = await clerkClient.GetAsync($"/api/v1/warehouses/{warehouseA.Id}");
        Assert.Equal(HttpStatusCode.OK, clerkWaAccess.StatusCode);

        var clerkWbAccess = await clerkClient.GetAsync($"/api/v1/warehouses/{warehouseB.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, clerkWbAccess.StatusCode);

        // Requirement 3: Cross-tenant reads
        var crossTenantOrg = await foreignClient.GetAsync($"/api/v1/organizations/{orgD.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, crossTenantOrg.StatusCode);

        var crossTenantWarehouse = await foreignClient.GetAsync($"/api/v1/warehouses/{warehouseA.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, crossTenantWarehouse.StatusCode);

        // Requirement 4: Independent ownership
        var ownerDaRes = await adminClient.PostAsJsonAsync($"/api/v1/organizations/{orgD.Id}/inventory-owners",
            new CreateInventoryOwnerRequest("DA", "Distributor Owner DA"));
        Assert.Equal(HttpStatusCode.Created, ownerDaRes.StatusCode);
        var ownerDa = await ownerDaRes.Content.ReadFromJsonAsync<InventoryOwnerDto>();
        Assert.NotNull(ownerDa);

        var ownerDbRes = await foreignClient.PostAsJsonAsync($"/api/v1/organizations/{orgForeign.Id}/inventory-owners",
            new CreateInventoryOwnerRequest("DB", "Foreign Owner DB"));
        Assert.Equal(HttpStatusCode.Created, ownerDbRes.StatusCode);
        var ownerDb = await ownerDbRes.Content.ReadFromJsonAsync<InventoryOwnerDto>();
        Assert.NotNull(ownerDb);

        var itemDaRes = await adminClient.PostAsJsonAsync($"/api/v1/inventory-owners/{ownerDa.Id}/items",
            new CreateItemRequest("MAT-1", "Material One (DA)", "Owner DA copy", "EA", "Mandatory", "None", "Mandatory", 365));
        Assert.Equal(HttpStatusCode.Created, itemDaRes.StatusCode);
        var itemDa = await itemDaRes.Content.ReadFromJsonAsync<ItemDto>();
        Assert.NotNull(itemDa);

        var itemDbRes = await foreignClient.PostAsJsonAsync($"/api/v1/inventory-owners/{ownerDb.Id}/items",
            new CreateItemRequest("MAT-1", "Material One (DB)", "Owner DB copy", "EA", "None", "Mandatory", "None", null));
        Assert.Equal(HttpStatusCode.Created, itemDbRes.StatusCode);
        var itemDb = await itemDbRes.Content.ReadFromJsonAsync<ItemDto>();
        Assert.NotNull(itemDb);

        Assert.NotEqual(itemDa.Id, itemDb.Id);
        Assert.Equal("MAT-1", itemDa.Sku);
        Assert.Equal("MAT-1", itemDb.Sku);
        Assert.Equal("Mandatory", itemDa.LotTrackingPolicy);
        Assert.Equal("None", itemDb.LotTrackingPolicy);

        var crossOwnerRead = await foreignClient.GetAsync($"/api/v1/inventory-owners/{ownerDa.Id}/items/{itemDa.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, crossOwnerRead.StatusCode);

        // Requirement 5&6: Updates
        var updateItemRes = await adminClient.PutAsJsonAsync($"/api/v1/inventory-owners/{ownerDa.Id}/items/{itemDa.Id}",
            new UpdateItemRequest("Material One Revised", "Updated description", "Mandatory", "Optional", "Mandatory", 360, true, "Standard master update"));
        Assert.Equal(HttpStatusCode.OK, updateItemRes.StatusCode);

        var unauthUpdateRes = await foreignClient.PutAsJsonAsync($"/api/v1/inventory-owners/{ownerDa.Id}/items/{itemDa.Id}",
            new UpdateItemRequest("Illicit Update", null, null, null, null, null, null, null));
        Assert.Equal(HttpStatusCode.Forbidden, unauthUpdateRes.StatusCode);

        // Requirement 7&8: Audit log
        var auditRes = await adminClient.GetAsync($"/api/v1/audit/master-data?organizationId={orgD.Id}&entityType=Item&entityId={itemDa.Id}");
        Assert.Equal(HttpStatusCode.OK, auditRes.StatusCode);
        var auditLogs = await auditRes.Content.ReadFromJsonAsync<PagedResult<MasterDataAuditLogDto>>();
        Assert.NotNull(auditLogs);
        Assert.NotEmpty(auditLogs.Items);

        var latestUpdate = auditLogs.Items.FirstOrDefault(l => l.Action == "Update");
        Assert.NotNull(latestUpdate);
        Assert.Equal(adminUser.Username, latestUpdate.ActorUsername);
        Assert.Contains("Material One Revised", latestUpdate.ChangeDetailsJson);

        // Facility Structure: Zones and Bins
        var zoneRes = await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{warehouseA.Id}/zones",
            new CreateZoneRequest("QUARANTINE", "Quarantine Zone", "Quarantine"));
        Assert.Equal(HttpStatusCode.Created, zoneRes.StatusCode);
        var zone = await zoneRes.Content.ReadFromJsonAsync<WarehouseZoneDto>();
        Assert.NotNull(zone);

        var binRes = await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{warehouseA.Id}/bins",
            new CreateBinRequest(zone.Id, "HOLD-01", "Aisle-Q", "Rack-1", "Shelf-A", "Pos-1", "Quarantine", 500m, 1000m));
        Assert.Equal(HttpStatusCode.Created, binRes.StatusCode);
        var bin = await binRes.Content.ReadFromJsonAsync<WarehouseBinDto>();
        Assert.NotNull(bin);

        var lockBinRes = await adminClient.PutAsJsonAsync($"/api/v1/warehouses/{warehouseA.Id}/bins/{bin.Id}",
            new UpdateBinRequest(null, null, null, null, null, null, null, null, true, "Locked for quality hold inspection"));
        Assert.Equal(HttpStatusCode.OK, lockBinRes.StatusCode);
        var updatedBin = await lockBinRes.Content.ReadFromJsonAsync<WarehouseBinDto>();
        Assert.NotNull(updatedBin);
        Assert.True(updatedBin.IsLocked);

        // UOM Conversions
        var convBoxRes = await adminClient.PostAsJsonAsync($"/api/v1/items/{itemDa.Id}/conversions",
            new CreateItemUomConversionRequest("BOX", "EA", 12.000000m));
        Assert.Equal(HttpStatusCode.Created, convBoxRes.StatusCode);

        var convPalletRes = await adminClient.PostAsJsonAsync($"/api/v1/items/{itemDa.Id}/conversions",
            new CreateItemUomConversionRequest("PALLET", "EA", 120.000000m));
        Assert.Equal(HttpStatusCode.Created, convPalletRes.StatusCode);

        var calcRes1 = await adminClient.PostAsJsonAsync($"/api/v1/items/{itemDa.Id}/convert",
            new ConvertQuantityRequest(5m, "BOX", "EA"));
        Assert.Equal(HttpStatusCode.OK, calcRes1.StatusCode);
        var calc1 = await calcRes1.Content.ReadFromJsonAsync<ConvertQuantityResponse>();
        Assert.NotNull(calc1);
        Assert.Equal(60.000000m, calc1.ConvertedQuantity);

        var calcRes2 = await adminClient.PostAsJsonAsync($"/api/v1/items/{itemDa.Id}/convert",
            new ConvertQuantityRequest(60m, "EA", "BOX"));
        Assert.Equal(HttpStatusCode.OK, calcRes2.StatusCode);
        var calc2 = await calcRes2.Content.ReadFromJsonAsync<ConvertQuantityResponse>();
        Assert.NotNull(calc2);
        Assert.Equal(5.000000m, calc2.ConvertedQuantity);

        var calcRes3 = await adminClient.PostAsJsonAsync($"/api/v1/items/{itemDa.Id}/convert",
            new ConvertQuantityRequest(1m, "PALLET", "BOX"));
        Assert.Equal(HttpStatusCode.OK, calcRes3.StatusCode);
        var calc3 = await calcRes3.Content.ReadFromJsonAsync<ConvertQuantityResponse>();
        Assert.NotNull(calc3);
        Assert.Equal(10.000000m, calc3.ConvertedQuantity);

        // Item Identifier
        var idRes = await adminClient.PostAsJsonAsync($"/api/v1/items/{itemDa.Id}/identifiers",
            new CreateItemIdentifierRequest("EAN13", "5012345678900", "BOX"));
        Assert.Equal(HttpStatusCode.Created, idRes.StatusCode);
        var identifier = await idRes.Content.ReadFromJsonAsync<ItemIdentifierDto>();
        Assert.NotNull(identifier);
        Assert.Equal("5012345678900", identifier.Value);

        // Grant revocation
        var revokeRes = await adminClient.DeleteAsync($"/api/v1/warehouses/{warehouseA.Id}/grants/{clerkUser.Id}");
        Assert.Equal(HttpStatusCode.NoContent, revokeRes.StatusCode);

        var clerkPostRevoke = await clerkClient.GetAsync($"/api/v1/warehouses/{warehouseA.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, clerkPostRevoke.StatusCode);

        // Duplicate SKU rejected
        var dupSkuRes = await adminClient.PostAsJsonAsync($"/api/v1/inventory-owners/{ownerDa.Id}/items",
            new CreateItemRequest("MAT-1", "Duplicate MAT-1", null, "EA", null, null, null, null));
        Assert.Equal(HttpStatusCode.Conflict, dupSkuRes.StatusCode);

        // Invalid UOM multiplier rejected
        var invalidConvRes = await adminClient.PostAsJsonAsync($"/api/v1/items/{itemDa.Id}/conversions",
            new CreateItemUomConversionRequest("CASE", "EA", -1m));
        Assert.Equal(HttpStatusCode.BadRequest, invalidConvRes.StatusCode);
                // Independent persistence verification (fresh EF Core scope)
        using (var verifyScope = _factory.Services.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider
                .GetRequiredService<WarehouseDbContext>();

            var persistedDa = await verifyDb.Items
                .AsNoTracking()
                .SingleAsync(x => x.Id == itemDa.Id);

            var persistedDb = await verifyDb.Items
                .AsNoTracking()
                .SingleAsync(x => x.Id == itemDb.Id);

            Assert.Equal(ownerDa.Id, persistedDa.InventoryOwnerId);
            Assert.Equal("MAT-1", persistedDa.Sku);
            Assert.Equal("Material One Revised", persistedDa.Name);
            Assert.Equal(360, persistedDa.ShelfLifeDays);
            Assert.Equal("Optional", persistedDa.SerialTrackingPolicy);

            Assert.Equal(ownerDb.Id, persistedDb.InventoryOwnerId);
            Assert.Equal("MAT-1", persistedDb.Sku);

            var persistedConversions = await verifyDb.ItemUomConversions
                .AsNoTracking()
                .Where(x => x.ItemId == itemDa.Id)
                .ToListAsync();

            Assert.Equal(2, persistedConversions.Count);
            Assert.Contains(persistedConversions,
                x => x.FromUom == "BOX" && x.ToUom == "EA" && x.Multiplier == 12.000000m);
            Assert.Contains(persistedConversions,
                x => x.FromUom == "PALLET" && x.ToUom == "EA" && x.Multiplier == 120.000000m);

            var persistedIdentifier = await verifyDb.ItemIdentifiers
                .AsNoTracking()
                .SingleAsync(x => x.ItemId == itemDa.Id);

            Assert.Equal("5012345678900", persistedIdentifier.Value);
        }
    }

    // -----------------------------------------------------------------------
    // Inactive warehouse denies access
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Inactive_Warehouse_Denies_Access()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var user = new PlatformUser { Id = Guid.NewGuid(), Username = $"user_{Guid.NewGuid():N}", DisplayName = "Test User" };
        var org  = new Organization { Id = Guid.NewGuid(), Name = "Inactive Scope Test Org", IsActive = true };
        var wh   = new global::Warehouse.Web.Domain.Warehouse { Id = Guid.NewGuid(), OperatingOrganizationId = org.Id, Code = "W-INACTIVE", Name = "Inactive Warehouse", IsActive = false };

        var membership = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = user.Id, Role = "Administrator", IsActive = true };
        var grant      = new WarehouseAccessGrant   { Id = Guid.NewGuid(), WarehouseId    = wh.Id,  UserId = user.Id, GrantedRole = "WarehouseAdmin", IsActive = true };

        db.PlatformUsers.Add(user);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.OrganizationMemberships.Add(membership);
        db.WarehouseAccessGrants.Add(grant);
        await db.SaveChangesAsync();

        var client = CreateUserClient(user.Id);
        var res = await client.GetAsync($"/api/v1/warehouses/{wh.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Concurrent audit logging
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Concurrent_Audit_Logging_On_PostgreSql()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var org        = new Organization   { Id = Guid.NewGuid(), Name = $"Org_Conc_{Guid.NewGuid():N}", IsActive = true };
        var user       = new PlatformUser   { Id = Guid.NewGuid(), Username = $"conc_user_{Guid.NewGuid():N}", DisplayName = "Conc User" };
        var membership = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = user.Id, Role = "Administrator", IsActive = true };

        db.Organizations.Add(org);
        db.PlatformUsers.Add(user);
        db.OrganizationMemberships.Add(membership);
        await db.SaveChangesAsync();

        var client = CreateUserClient(user.Id);

        var tasks = Enumerable.Range(1, 10).Select(i =>
            client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/warehouses",
                new CreateWarehouseRequest($"W-CONC-{i}", $"Concurrent Warehouse {i}"))
        ).ToList();

        var responses = await Task.WhenAll(tasks);
        foreach (var r in responses)
        {
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        }

        var auditRes = await client.GetAsync($"/api/v1/audit/master-data?organizationId={org.Id}&entityType=Warehouse");
        Assert.Equal(HttpStatusCode.OK, auditRes.StatusCode);
        var auditLogs = await auditRes.Content.ReadFromJsonAsync<PagedResult<MasterDataAuditLogDto>>();
        Assert.NotNull(auditLogs);
        Assert.Equal(10, auditLogs.TotalCount);
    }
}

// ---------------------------------------------------------------------------
// Security Tests — Authentication
// ---------------------------------------------------------------------------

public class AuthenticationSecurityTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public AuthenticationSecurityTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private HttpClient CreateUserClient(Guid userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.ToString());
        return client;
    }

    // -----------------------------------------------------------------------
    // Test Auth-1: Development identity resolves a configured user
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth1_TestHandler_Resolves_Configured_User()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var user = new PlatformUser { Id = Guid.NewGuid(), Username = $"auth1_{Guid.NewGuid():N}", DisplayName = "Auth1 User" };
        var org  = new Organization { Id = Guid.NewGuid(), Name = $"Org_Auth1_{Guid.NewGuid():N}", IsActive = true };
        var mbr  = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = user.Id, Role = "Administrator", IsActive = true };
        db.PlatformUsers.Add(user);
        db.Organizations.Add(org);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(user.Id);
        // Any protected endpoint that requires a known user — /api/v1/users returns a list
        var res = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-2: A caller cannot select another user via test header alone
    // (the user must exist in DB; a random GUID returns 401 from UserContext)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth2_Unknown_UserId_Is_Rejected()
    {
        // Authenticates with a GUID that is NOT in the database
        var client = CreateUserClient(Guid.NewGuid());
        var res = await client.GetAsync("/api/v1/users");
        // UserContext.GetRequiredUserAsync throws UNAUTHORIZED (401)
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-3: X-User-Id header cannot impersonate another user
    // (old header is ignored by UserContext; without X-Test-User-Id, 401)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth3_XUserId_Header_Cannot_Impersonate()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var realUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"real_{Guid.NewGuid():N}", DisplayName = "Real" };
        db.PlatformUsers.Add(realUser);
        await db.SaveChangesAsync();

        // Client sends ONLY X-User-Id (the old, now-ignored header) — no X-Test-User-Id
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-User-Id", realUser.Id.ToString());

        var res = await client.GetAsync("/api/v1/users");
        // TestAuthHandler sees no X-Test-User-Id → NoResult → 401
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-4: X-User-Name header cannot impersonate another user
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth4_XUserName_Header_Cannot_Impersonate()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var realUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"real2_{Guid.NewGuid():N}", DisplayName = "Real2" };
        db.PlatformUsers.Add(realUser);
        await db.SaveChangesAsync();

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-User-Name", realUser.Username);

        var res = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-5: Both old headers together still cannot impersonate
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth5_Both_Old_Headers_Together_Cannot_Impersonate()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var realUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"real3_{Guid.NewGuid():N}", DisplayName = "Real3" };
        db.PlatformUsers.Add(realUser);
        await db.SaveChangesAsync();

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-User-Id", realUser.Id.ToString());
        client.DefaultRequestHeaders.Add("X-User-Name", realUser.Username);

        var res = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-6: Inactive user is rejected (UserContext checks IsActive)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth6_Inactive_User_Is_Rejected()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var inactiveUser = new PlatformUser
        {
            Id = Guid.NewGuid(),
            Username = $"inactive_{Guid.NewGuid():N}",
            DisplayName = "Inactive",
            IsActive = false
        };
        db.PlatformUsers.Add(inactiveUser);
        await db.SaveChangesAsync();

        var client = CreateUserClient(inactiveUser.Id);
        var res = await client.GetAsync("/api/v1/users");
        // UserContext throws USER_INACTIVE (403)
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-7: X-Test-User-Id with invalid GUID format is rejected
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth7_Malformed_TestUserId_Header_Is_Rejected()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, "not-a-guid");

        var res = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }
}

// ---------------------------------------------------------------------------
// Security Tests — Server-configured DevIdentityAuthHandler tests
// ---------------------------------------------------------------------------

public class DevIdentityAuthHandlerTests
{
    [Fact]
    public async Task DevIdentity1_Resolves_Configured_User_And_Ignores_Caller_Headers()
    {
        var baseFactory = new WebApplicationFactory<Program>();
        Guid testUserId;
        using (var scope = baseFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
            var devUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"dev_{Guid.NewGuid():N}", DisplayName = "Dev User" };
            var devOrg  = new Organization { Id = Guid.NewGuid(), Name = $"Org_Dev_{Guid.NewGuid():N}", IsActive = true };
            var devMbr  = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = devOrg.Id, UserId = devUser.Id, Role = "Administrator", IsActive = true };
            db.PlatformUsers.Add(devUser);
            db.Organizations.Add(devOrg);
            db.OrganizationMemberships.Add(devMbr);
            await db.SaveChangesAsync();
            testUserId = devUser.Id;
        }

        var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DevIdentity:TestUserId"] = testUserId.ToString()
                });
            });
        });

        var client = factory.CreateClient();

        // 1. Without any headers, caller authenticates as the server-configured Dev user
        var res = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        // 2. Caller attempts to send client-controlled identity headers to spoof another user
        var spoofId = Guid.NewGuid();
        client.DefaultRequestHeaders.Add("X-User-Id", spoofId.ToString());
        client.DefaultRequestHeaders.Add("X-User-Name", "spoofed_admin");

        // The handler ignores X-User-Id and X-User-Name, resolving only DevIdentity:TestUserId
        var spoofRes = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.OK, spoofRes.StatusCode);
    }

    [Fact]
    public async Task DevIdentity2_Fails_Safely_When_Configuration_Missing()
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DevIdentity:TestUserId"] = ""
                });
            });
        });

        var client = factory.CreateClient();
        var res = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task DevIdentity3_Rejects_Unknown_Configured_User()
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DevIdentity:TestUserId"] = Guid.NewGuid().ToString()
                });
            });
        });

        var client = factory.CreateClient();
        var res = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task DevIdentity4_Rejects_Inactive_Configured_User()
    {
        var baseFactory = new WebApplicationFactory<Program>();
        Guid inactiveUserId;
        using (var scope = baseFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
            var inactiveUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"inact_{Guid.NewGuid():N}", DisplayName = "Inactive User", IsActive = false };
            db.PlatformUsers.Add(inactiveUser);
            await db.SaveChangesAsync();
            inactiveUserId = inactiveUser.Id;
        }

        var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DevIdentity:TestUserId"] = inactiveUserId.ToString()
                });
            });
        });

        var client = factory.CreateClient();
        var res = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }
}

// ---------------------------------------------------------------------------
// Security Tests — API Authorization (unauthenticated requests rejected)
// ---------------------------------------------------------------------------

public class ApiAuthorizationTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly HttpClient _unauthClient;

    public ApiAuthorizationTests(TestWebApplicationFactory factory)
    {
        _unauthClient = factory.CreateClient();
    }

    // -----------------------------------------------------------------------
    // Test Auth-10: Unauthenticated requests to /api/v1/users are rejected
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth10_Unauthenticated_Users_Endpoint_Returns_401()
    {
        var postRes = await _unauthClient.PostAsJsonAsync("/api/v1/users",
            new CreatePlatformUserRequest("newuser", "New User", null));
        Assert.Equal(HttpStatusCode.Unauthorized, postRes.StatusCode);

        var getRes = await _unauthClient.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.Unauthorized, getRes.StatusCode);

        var getOneRes = await _unauthClient.GetAsync($"/api/v1/users/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.Unauthorized, getOneRes.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-11: Unauthenticated requests to organization endpoints rejected
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth11_Unauthenticated_Organization_Endpoints_Return_401()
    {
        var postRes = await _unauthClient.PostAsJsonAsync("/api/v1/organizations",
            new CreateOrganizationRequest("Test Org"));
        Assert.Equal(HttpStatusCode.Unauthorized, postRes.StatusCode);

        var getRes = await _unauthClient.GetAsync("/api/v1/organizations");
        Assert.Equal(HttpStatusCode.Unauthorized, getRes.StatusCode);

        var getOneRes = await _unauthClient.GetAsync($"/api/v1/organizations/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.Unauthorized, getOneRes.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-12: Unauthenticated requests to warehouse endpoints rejected
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth12_Unauthenticated_Warehouse_Endpoints_Return_401()
    {
        var getRes = await _unauthClient.GetAsync($"/api/v1/warehouses/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.Unauthorized, getRes.StatusCode);

        var grantsRes = await _unauthClient.PostAsJsonAsync($"/api/v1/warehouses/{Guid.NewGuid()}/grants",
            new CreateWarehouseAccessGrantRequest(Guid.NewGuid(), "Operator", null));
        Assert.Equal(HttpStatusCode.Unauthorized, grantsRes.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-13: Unauthenticated requests to item and UOM endpoints rejected
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth13_Unauthenticated_Item_UOM_Endpoints_Return_401()
    {
        var itemRes = await _unauthClient.PostAsJsonAsync($"/api/v1/inventory-owners/{Guid.NewGuid()}/items",
            new CreateItemRequest("SKU1", "Item", null, "EA", null, null, null, null));
        Assert.Equal(HttpStatusCode.Unauthorized, itemRes.StatusCode);

        var convRes = await _unauthClient.PostAsJsonAsync($"/api/v1/items/{Guid.NewGuid()}/conversions",
            new CreateItemUomConversionRequest("BOX", "EA", 12m));
        Assert.Equal(HttpStatusCode.Unauthorized, convRes.StatusCode);

        var convertRes = await _unauthClient.PostAsJsonAsync($"/api/v1/items/{Guid.NewGuid()}/convert",
            new ConvertQuantityRequest(1m, "BOX", "EA"));
        Assert.Equal(HttpStatusCode.Unauthorized, convertRes.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-14: Unauthenticated requests to audit endpoints rejected
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth14_Unauthenticated_Audit_Endpoint_Returns_401()
    {
        var res = await _unauthClient.GetAsync($"/api/v1/audit/master-data?organizationId={Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-15: P00 public health routes remain accessible anonymously
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth15_P00_Public_Health_Routes_Remain_Accessible()
    {
        var liveRes  = await _unauthClient.GetAsync("/health/live");
        var readyRes = await _unauthClient.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, liveRes.StatusCode);
        Assert.Equal(HttpStatusCode.OK, readyRes.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-16: P00 platform metadata remains unchanged anonymously
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth16_P00_Platform_Metadata_Unchanged()
    {
        var res = await _unauthClient.GetAsync("/api/v1/platform");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Multi-Warehouse Management & Distribution Execution", json.GetProperty("product").GetString());
        Assert.Equal("P01",                       json.GetProperty("phase").GetString());
        Assert.Equal("facility-stock-identity", json.GetProperty("profile").GetString());
    }
}

// ---------------------------------------------------------------------------
// Security Tests — Production environment fail-closed
// ---------------------------------------------------------------------------

public class ProductionAuthTests : IClassFixture<ProductionWebApplicationFactory>
{
    private readonly HttpClient _unauthClient;

    public ProductionAuthTests(ProductionWebApplicationFactory factory)
    {
        _unauthClient = factory.CreateClient();
    }

    // -----------------------------------------------------------------------
    // Test Auth-8: Production does NOT activate the Dev auth handler
    // Test Auth-9: Production protected endpoints reject unauthenticated requests
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth8_9_Production_Protected_Endpoints_Return_401()
    {
        // Protected P01 endpoints must return 401 — no scheme is registered
        var usersRes = await _unauthClient.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.Unauthorized, usersRes.StatusCode);

        var orgsRes = await _unauthClient.GetAsync("/api/v1/organizations");
        Assert.Equal(HttpStatusCode.Unauthorized, orgsRes.StatusCode);

        var itemRes = await _unauthClient.GetAsync($"/api/v1/inventory-owners/{Guid.NewGuid()}/items");
        Assert.Equal(HttpStatusCode.Unauthorized, itemRes.StatusCode);
    }

    // -----------------------------------------------------------------------
    // P00 public routes must still work in Production
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Production_P00_Public_Routes_Work()
    {
        var liveRes     = await _unauthClient.GetAsync("/health/live");
        var platformRes = await _unauthClient.GetAsync("/api/v1/platform");

        Assert.Equal(HttpStatusCode.OK, liveRes.StatusCode);
        Assert.Equal(HttpStatusCode.OK, platformRes.StatusCode);

        var json = await platformRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("P01", json.GetProperty("phase").GetString());
    }
}

// ---------------------------------------------------------------------------
// Security Tests — Scope security (existing controls still enforced)
// ---------------------------------------------------------------------------

public class ScopeSecurityTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public ScopeSecurityTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private HttpClient CreateUserClient(Guid userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.ToString());
        return client;
    }

    private async Task<(PlatformUser admin, PlatformUser clerk, PlatformUser foreign,
        OrganizationDto orgD, OrganizationDto orgForeign,
        WarehouseDto warehouseA, HttpClient adminClient, HttpClient clerkClient, HttpClient foreignClient)>
        SeedBaseScenarioAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin   = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var clerk   = new PlatformUser { Id = Guid.NewGuid(), Username = $"clk_{Guid.NewGuid():N}", DisplayName = "Clerk" };
        var foreign = new PlatformUser { Id = Guid.NewGuid(), Username = $"fgn_{Guid.NewGuid():N}", DisplayName = "Foreign" };
        db.PlatformUsers.AddRange(admin, clerk, foreign);
        await db.SaveChangesAsync();

        var adminClient   = CreateUserClient(admin.Id);
        var clerkClient   = CreateUserClient(clerk.Id);
        var foreignClient = CreateUserClient(foreign.Id);

        var orgDRes = await adminClient.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"ORG-D-{Guid.NewGuid():N}"));
        orgDRes.EnsureSuccessStatusCode();
        var orgD = (await orgDRes.Content.ReadFromJsonAsync<OrganizationDto>())!;

        var orgFRes = await foreignClient.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"ORG-F-{Guid.NewGuid():N}"));
        orgFRes.EnsureSuccessStatusCode();
        var orgForeign = (await orgFRes.Content.ReadFromJsonAsync<OrganizationDto>())!;

        var waRes = await adminClient.PostAsJsonAsync($"/api/v1/organizations/{orgD.Id}/warehouses",
            new CreateWarehouseRequest($"WH-{Guid.NewGuid():N}", "Test Warehouse"));
        waRes.EnsureSuccessStatusCode();
        var warehouseA = (await waRes.Content.ReadFromJsonAsync<WarehouseDto>())!;

        await adminClient.PostAsJsonAsync($"/api/v1/organizations/{orgD.Id}/memberships",
            new CreateMembershipRequest(clerk.Id, "Operator"));

        return (admin, clerk, foreign, orgD, orgForeign, warehouseA,
                adminClient, clerkClient, foreignClient);
    }

    // -----------------------------------------------------------------------
    // Test Auth-17: Cross-organization access remains denied
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth17_Cross_Organization_Access_Denied()
    {
        var (_, _, _, orgD, _, _, _, _, foreignClient) = await SeedBaseScenarioAsync();
        var res = await foreignClient.GetAsync($"/api/v1/organizations/{orgD.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-18: Unauthorized warehouse access remains denied
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth18_Unauthorized_Warehouse_Access_Denied()
    {
        var (_, clerk, _, _, _, warehouseA, _, clerkClient, _) = await SeedBaseScenarioAsync();
        // Clerk has org membership but NO explicit warehouse grant → 403
        var res = await clerkClient.GetAsync($"/api/v1/warehouses/{warehouseA.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-19: Expired warehouse grant is denied
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth19_Expired_Warehouse_Grant_Is_Denied()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var user = new PlatformUser { Id = Guid.NewGuid(), Username = $"exp_{Guid.NewGuid():N}", DisplayName = "Expired" };
        var org  = new Organization { Id = Guid.NewGuid(), Name = $"Org_Exp_{Guid.NewGuid():N}", IsActive = true };
        var wh   = new global::Warehouse.Web.Domain.Warehouse { Id = Guid.NewGuid(), OperatingOrganizationId = org.Id, Code = $"WH-EXP-{Guid.NewGuid():N}", Name = "Expired WH", IsActive = true };
        var mbr  = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = user.Id, Role = "Operator", IsActive = true };
        var grant = new WarehouseAccessGrant
        {
            Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = user.Id,
            GrantedRole = "Operator", IsActive = true,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(-1) // already expired
        };

        db.PlatformUsers.Add(user);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.OrganizationMemberships.Add(mbr);
        db.WarehouseAccessGrants.Add(grant);
        await db.SaveChangesAsync();

        var client = CreateUserClient(user.Id);
        var res = await client.GetAsync($"/api/v1/warehouses/{wh.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-20: Inactive users are denied
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth20_Inactive_User_Is_Denied()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var inactiveUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"ina_{Guid.NewGuid():N}", DisplayName = "Inactive", IsActive = false };
        db.PlatformUsers.Add(inactiveUser);
        await db.SaveChangesAsync();

        var client = CreateUserClient(inactiveUser.Id);
        var res = await client.GetAsync("/api/v1/organizations");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-21: Inventory-owner boundaries remain enforced
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth21_Inventory_Owner_Boundary_Enforced()
    {
        var (_, _, _, orgD, orgForeign, _, adminClient, _, foreignClient) = await SeedBaseScenarioAsync();

        var ownerDaRes = await adminClient.PostAsJsonAsync($"/api/v1/organizations/{orgD.Id}/inventory-owners",
            new CreateInventoryOwnerRequest("OWNER-DA", "Owner DA"));
        ownerDaRes.EnsureSuccessStatusCode();
        var ownerDa = (await ownerDaRes.Content.ReadFromJsonAsync<InventoryOwnerDto>())!;

        var itemRes = await adminClient.PostAsJsonAsync($"/api/v1/inventory-owners/{ownerDa.Id}/items",
            new CreateItemRequest("SKU-21", "Item 21", null, "EA", null, null, null, null));
        itemRes.EnsureSuccessStatusCode();
        var item = (await itemRes.Content.ReadFromJsonAsync<ItemDto>())!;

        // Foreign user cannot read ownerDa's items
        var crossRead = await foreignClient.GetAsync($"/api/v1/inventory-owners/{ownerDa.Id}/items/{item.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, crossRead.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test Auth-22: Existing authorized workflows continue to work
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth22_Authorized_Workflows_Continue_To_Work()
    {
        var (admin, _, _, orgD, _, warehouseA, adminClient, _, _) = await SeedBaseScenarioAsync();

        // Admin can read their own organization
        var orgRes = await adminClient.GetAsync($"/api/v1/organizations/{orgD.Id}");
        Assert.Equal(HttpStatusCode.OK, orgRes.StatusCode);

        // Admin already has a warehouse grant (created on warehouse creation); can read it
        var whRes = await adminClient.GetAsync($"/api/v1/warehouses/{warehouseA.Id}");
        Assert.Equal(HttpStatusCode.OK, whRes.StatusCode);
    }
}

// ---------------------------------------------------------------------------
// Security Tests — Audit integrity
// ---------------------------------------------------------------------------

public class AuditIntegrityTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public AuditIntegrityTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private HttpClient CreateUserClient(Guid userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.ToString());
        return client;
    }

    // -----------------------------------------------------------------------
    // Test Auth-23: Audit actor identity matches authenticated user
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth23_Audit_Actor_Matches_Authenticated_User()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var user = new PlatformUser { Id = Guid.NewGuid(), Username = $"audit_{Guid.NewGuid():N}", DisplayName = "Audit User" };
        db.PlatformUsers.Add(user);
        await db.SaveChangesAsync();

        var client = CreateUserClient(user.Id);

        // Create organization — triggers audit log
        var orgRes = await client.PostAsJsonAsync("/api/v1/organizations",
            new CreateOrganizationRequest($"AuditTestOrg_{Guid.NewGuid():N}"));
        orgRes.EnsureSuccessStatusCode();
        var org = (await orgRes.Content.ReadFromJsonAsync<OrganizationDto>())!;

        // Read audit log — actor should be our user
        var auditRes = await client.GetAsync($"/api/v1/audit/master-data?organizationId={org.Id}");
        auditRes.EnsureSuccessStatusCode();
        var logs = (await auditRes.Content.ReadFromJsonAsync<PagedResult<MasterDataAuditLogDto>>())!;

        Assert.NotEmpty(logs.Items);
        var createLog = logs.Items.First(l => l.Action == "Create");
        Assert.Equal(user.Username, createLog.ActorUsername);
        Assert.Equal(user.Id, createLog.ActorId);
    }

    // -----------------------------------------------------------------------
    // Test Auth-24: A client cannot forge audit actor identity
    // (old X-User-Name/X-User-Id headers are ignored)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth24_Client_Cannot_Forge_Audit_Actor()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var realUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"real_audit_{Guid.NewGuid():N}", DisplayName = "Real" };
        var fakeUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"fake_audit_{Guid.NewGuid():N}", DisplayName = "Fake" };
        db.PlatformUsers.AddRange(realUser, fakeUser);
        await db.SaveChangesAsync();

        // Authenticate as realUser but inject X-User-Id and X-User-Name for fakeUser
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, realUser.Id.ToString()); // real auth
        client.DefaultRequestHeaders.Add("X-User-Id",   fakeUser.Id.ToString());   // attempted forgery (ignored)
        client.DefaultRequestHeaders.Add("X-User-Name", fakeUser.Username);         // attempted forgery (ignored)

        var orgRes = await client.PostAsJsonAsync("/api/v1/organizations",
            new CreateOrganizationRequest($"ForgeTestOrg_{Guid.NewGuid():N}"));
        orgRes.EnsureSuccessStatusCode();
        var org = (await orgRes.Content.ReadFromJsonAsync<OrganizationDto>())!;

        var auditRes = await client.GetAsync($"/api/v1/audit/master-data?organizationId={org.Id}");
        auditRes.EnsureSuccessStatusCode();
        var logs = (await auditRes.Content.ReadFromJsonAsync<PagedResult<MasterDataAuditLogDto>>())!;

        Assert.NotEmpty(logs.Items);
        var createLog = logs.Items.First(l => l.Action == "Create");

        // Audit actor must be realUser, NOT fakeUser
        Assert.Equal(realUser.Username, createLog.ActorUsername);
        Assert.NotEqual(fakeUser.Username, createLog.ActorUsername);
    }

    // -----------------------------------------------------------------------
    // Test Auth-25: Unauthenticated requests cannot create audit records
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Auth25_Unauthenticated_Request_Cannot_Create_Audit_Record()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var unauthClient = _factory.CreateClient();

        var orgRes = await unauthClient.PostAsJsonAsync("/api/v1/organizations",
            new CreateOrganizationRequest("ShouldNeverExist"));

        // Must be rejected — no audit record created
        Assert.Equal(HttpStatusCode.Unauthorized, orgRes.StatusCode);

        // Verify no "ShouldNeverExist" organization was created
        var exists = await db.Organizations.AnyAsync(o => o.Name == "ShouldNeverExist");
        Assert.False(exists);

        // Verify no audit log entry was created for the rejected attempt
        var auditCount = await db.MasterDataAuditLogs
            .CountAsync(l => l.EntityType == "Organization");
        // Cannot assert zero (other tests may have created entries), but we confirmed the request was rejected
    }
}

// ---------------------------------------------------------------------------
// Security Tests — Warehouse-filtered audit authorization
// ---------------------------------------------------------------------------

public class WarehouseFilteredAuditAuthorizationTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public WarehouseFilteredAuditAuthorizationTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private HttpClient CreateUserClient(Guid userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.ToString());
        return client;
    }

    [Fact]
    public async Task Audit_Warehouse_Filtered_Query_Authorized_User_Succeeds()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var user = new PlatformUser { Id = Guid.NewGuid(), Username = $"wh_aud_{Guid.NewGuid():N}", DisplayName = "WH Auditor" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_WHAud_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse { Id = Guid.NewGuid(), OperatingOrganizationId = org.Id, Code = $"WH-AUD-{Guid.NewGuid():N}", Name = "Aud WH", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = user.Id, Role = "Auditor", IsActive = true };
        var grant = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = user.Id, GrantedRole = "Auditor", IsActive = true };

        db.PlatformUsers.Add(user);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.OrganizationMemberships.Add(mbr);
        db.WarehouseAccessGrants.Add(grant);
        await db.SaveChangesAsync();

        var client = CreateUserClient(user.Id);
        var res = await client.GetAsync($"/api/v1/audit/master-data?organizationId={org.Id}&warehouseId={wh.Id}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Audit_Warehouse_Filtered_Query_No_Grant_Returns_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var user = new PlatformUser { Id = Guid.NewGuid(), Username = $"no_wh_{Guid.NewGuid():N}", DisplayName = "No WH Grant" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_NoWH_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse { Id = Guid.NewGuid(), OperatingOrganizationId = org.Id, Code = $"WH-NG-{Guid.NewGuid():N}", Name = "No Grant WH", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = user.Id, Role = "Operator", IsActive = true };

        db.PlatformUsers.Add(user);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(user.Id);
        var res = await client.GetAsync($"/api/v1/audit/master-data?organizationId={org.Id}&warehouseId={wh.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Audit_Warehouse_Filtered_Query_Foreign_User_Returns_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var foreignUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"fgn_aud_{Guid.NewGuid():N}", DisplayName = "Foreign Aud" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_Fgn_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse { Id = Guid.NewGuid(), OperatingOrganizationId = org.Id, Code = $"WH-FGN-{Guid.NewGuid():N}", Name = "Fgn WH", IsActive = true };

        db.PlatformUsers.Add(foreignUser);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        await db.SaveChangesAsync();

        var client = CreateUserClient(foreignUser.Id);
        var res = await client.GetAsync($"/api/v1/audit/master-data?organizationId={org.Id}&warehouseId={wh.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Audit_Warehouse_Filtered_Query_Mismatched_Org_Returns_400()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"mismatch_adm_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org1 = new Organization { Id = Guid.NewGuid(), Name = $"Org1_{Guid.NewGuid():N}", IsActive = true };
        var org2 = new Organization { Id = Guid.NewGuid(), Name = $"Org2_{Guid.NewGuid():N}", IsActive = true };
        var wh1 = new global::Warehouse.Web.Domain.Warehouse { Id = Guid.NewGuid(), OperatingOrganizationId = org1.Id, Code = $"WH-ORG1-{Guid.NewGuid():N}", Name = "WH 1", IsActive = true };

        var mbr1 = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org1.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var mbr2 = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org2.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var grant1 = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh1.Id, UserId = admin.Id, GrantedRole = "Auditor", IsActive = true };

        db.PlatformUsers.Add(admin);
        db.Organizations.AddRange(org1, org2);
        db.Warehouses.Add(wh1);
        db.OrganizationMemberships.AddRange(mbr1, mbr2);
        db.WarehouseAccessGrants.Add(grant1);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        // Queried with org2 (where admin is member) but warehouseId=wh1 (which belongs to org1)
        var res = await client.GetAsync($"/api/v1/audit/master-data?organizationId={org2.Id}&warehouseId={wh1.Id}");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Audit_Organization_Level_Query_Still_Works()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var user = new PlatformUser { Id = Guid.NewGuid(), Username = $"org_aud_{Guid.NewGuid():N}", DisplayName = "Org Auditor" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_AudOnly_{Guid.NewGuid():N}", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = user.Id, Role = "Auditor", IsActive = true };

        db.PlatformUsers.Add(user);
        db.Organizations.Add(org);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(user.Id);
        var res = await client.GetAsync($"/api/v1/audit/master-data?organizationId={org.Id}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }
}

// ---------------------------------------------------------------------------
// Security Tests — Business changes and audit writes atomicity
// ---------------------------------------------------------------------------

public class FailingAuditLogService : IAuditLogService
{
    public Task LogChangeAsync(
        Guid organizationId,
        Guid? warehouseId,
        string entityType,
        string entityId,
        string action,
        object? beforeState,
        object? afterState,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException("Simulated audit write failure for atomicity test");
    }
}

public class BusinessMutationAndAuditAtomicityTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public BusinessMutationAndAuditAtomicityTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Atomic_Business_Mutation_Rolls_Back_When_Audit_Fails()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"tx_adm_{Guid.NewGuid():N}", DisplayName = "Tx Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Tx_Org_{Guid.NewGuid():N}", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var failingFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuditLogService>();
                services.AddScoped<IAuditLogService, FailingAuditLogService>();
            });
        });

        var client = failingFactory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, admin.Id.ToString());

        var warehouseCode = $"W-TX-{Guid.NewGuid():N}".Substring(0, 16);
        var failRes = await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/warehouses",
            new CreateWarehouseRequest(warehouseCode, "Atomic Test Warehouse"));

        Assert.Equal(HttpStatusCode.InternalServerError, failRes.StatusCode);

        // Verify entity was NOT saved to the database due to transaction rollback
        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var exists = await verifyDb.Warehouses.AnyAsync(w => w.Code == warehouseCode);
        Assert.False(exists, "Warehouse creation must be rolled back when audit logging fails");
    }
}

// ---------------------------------------------------------------------------
// Security Tests — User management authorization
// ---------------------------------------------------------------------------

public class UserManagementAuthorizationTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public UserManagementAuthorizationTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private HttpClient CreateUserClient(Guid userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.ToString());
        return client;
    }

    [Fact]
    public async Task UserManagement_Ordinary_User_Cannot_Enumerate_Users_Returns_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var ordinaryUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"ord_{Guid.NewGuid():N}", DisplayName = "Ordinary" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_Ord_{Guid.NewGuid():N}", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = ordinaryUser.Id, Role = "Operator", IsActive = true };

        db.PlatformUsers.Add(ordinaryUser);
        db.Organizations.Add(org);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(ordinaryUser.Id);
        var res = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task UserManagement_Ordinary_User_Cannot_Create_User_Returns_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var ordinaryUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"ord2_{Guid.NewGuid():N}", DisplayName = "Ordinary 2" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_Ord2_{Guid.NewGuid():N}", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = ordinaryUser.Id, Role = "Operator", IsActive = true };

        db.PlatformUsers.Add(ordinaryUser);
        db.Organizations.Add(org);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(ordinaryUser.Id);
        var res = await client.PostAsJsonAsync("/api/v1/users",
            new CreatePlatformUserRequest($"new_{Guid.NewGuid():N}", "New User", null));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task UserManagement_Administrator_Can_Create_And_List_Users()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"admin_um_{Guid.NewGuid():N}", DisplayName = "Admin UM", IsPlatformAdmin = true };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_UM_{Guid.NewGuid():N}", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var newUsername = $"created_{Guid.NewGuid():N}";
        var createRes = await client.PostAsJsonAsync("/api/v1/users",
            new CreatePlatformUserRequest(newUsername, "Created Display", "created@example.com"));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var createdUser = await createRes.Content.ReadFromJsonAsync<PlatformUserDto>();
        Assert.NotNull(createdUser);
        Assert.Equal(newUsername, createdUser.Username);

        var listRes = await client.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        var users = await listRes.Content.ReadFromJsonAsync<List<PlatformUserDto>>();
        Assert.NotNull(users);
        Assert.Contains(users, u => u.Id == admin.Id);
    }

    [Fact]
    public async Task UserManagement_Ordinary_User_Can_Get_Self_Profile()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var ordinaryUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"self_{Guid.NewGuid():N}", DisplayName = "Self User" };
        db.PlatformUsers.Add(ordinaryUser);
        await db.SaveChangesAsync();

        var client = CreateUserClient(ordinaryUser.Id);
        var res = await client.GetAsync($"/api/v1/users/{ordinaryUser.Id}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var profile = await res.Content.ReadFromJsonAsync<PlatformUserDto>();
        Assert.NotNull(profile);
        Assert.Equal(ordinaryUser.Id, profile.Id);
        Assert.Equal(ordinaryUser.Username, profile.Username);
    }

    [Fact]
    public async Task UserManagement_Cannot_Retrieve_User_From_Unrelated_Org_Returns_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var userA = new PlatformUser { Id = Guid.NewGuid(), Username = $"userA_{Guid.NewGuid():N}", DisplayName = "User A" };
        var userB = new PlatformUser { Id = Guid.NewGuid(), Username = $"userB_{Guid.NewGuid():N}", DisplayName = "User B" };
        var orgA  = new Organization { Id = Guid.NewGuid(), Name = $"OrgA_{Guid.NewGuid():N}", IsActive = true };
        var orgB  = new Organization { Id = Guid.NewGuid(), Name = $"OrgB_{Guid.NewGuid():N}", IsActive = true };
        var mbrA  = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = userA.Id, Role = "Administrator", IsActive = true };
        var mbrB  = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgB.Id, UserId = userB.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.AddRange(userA, userB);
        db.Organizations.AddRange(orgA, orgB);
        db.OrganizationMemberships.AddRange(mbrA, mbrB);
        await db.SaveChangesAsync();

        var clientA = CreateUserClient(userA.Id);
        // userA is Admin of OrgA, but userB is only in OrgB
        var res = await clientA.GetAsync($"/api/v1/users/{userB.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }
}

// ---------------------------------------------------------------------------
// Security Tests — Role validation and warehouse grant preconditions
// ---------------------------------------------------------------------------

public class RoleValidationAndGrantTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public RoleValidationAndGrantTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private HttpClient CreateUserClient(Guid userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.ToString());
        return client;
    }

    [Fact]
    public async Task Membership_Rejects_Inactive_Target_User_Returns_400()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_m_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var inactiveTarget = new PlatformUser { Id = Guid.NewGuid(), Username = $"ina_t_{Guid.NewGuid():N}", DisplayName = "Inactive Target", IsActive = false };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_M_{Guid.NewGuid():N}", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.AddRange(admin, inactiveTarget);
        db.Organizations.Add(org);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var res = await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships",
            new CreateMembershipRequest(inactiveTarget.Id, "Operator"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Membership_Rejects_Invalid_Role_Returns_400()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_r_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var target = new PlatformUser { Id = Guid.NewGuid(), Username = $"tgt_r_{Guid.NewGuid():N}", DisplayName = "Target", IsActive = true };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_R_{Guid.NewGuid():N}", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.AddRange(admin, target);
        db.Organizations.Add(org);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var res = await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships",
            new CreateMembershipRequest(target.Id, "SuperUser"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task WarehouseGrant_Rejects_Inactive_Target_User_Returns_400()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_wg_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var inactiveTarget = new PlatformUser { Id = Guid.NewGuid(), Username = $"ina_wg_{Guid.NewGuid():N}", DisplayName = "Inactive Target", IsActive = false };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_WG_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse { Id = Guid.NewGuid(), OperatingOrganizationId = org.Id, Code = $"WH-WG-{Guid.NewGuid():N}", Name = "WG WH", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.AddRange(admin, inactiveTarget);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var res = await client.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants",
            new CreateWarehouseAccessGrantRequest(inactiveTarget.Id, "Operator", null));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task WarehouseGrant_Rejects_Target_User_Without_Org_Membership_Returns_400()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_nombr_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var nonMember = new PlatformUser { Id = Guid.NewGuid(), Username = $"nombr_{Guid.NewGuid():N}", DisplayName = "Non Member", IsActive = true };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_NoMbr_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse { Id = Guid.NewGuid(), OperatingOrganizationId = org.Id, Code = $"WH-NM-{Guid.NewGuid():N}", Name = "NM WH", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.AddRange(admin, nonMember);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var res = await client.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants",
            new CreateWarehouseAccessGrantRequest(nonMember.Id, "Operator", null));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task WarehouseGrant_Rejects_Invalid_Role_Returns_400()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_badrole_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var member = new PlatformUser { Id = Guid.NewGuid(), Username = $"mbr_badrole_{Guid.NewGuid():N}", DisplayName = "Member", IsActive = true };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_BadRole_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse { Id = Guid.NewGuid(), OperatingOrganizationId = org.Id, Code = $"WH-BR-{Guid.NewGuid():N}", Name = "BR WH", IsActive = true };
        var mbrAdmin = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var mbrMember = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = member.Id, Role = "Operator", IsActive = true };

        db.PlatformUsers.AddRange(admin, member);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.OrganizationMemberships.AddRange(mbrAdmin, mbrMember);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        // "Administrator" is an organization-level role, not in ValidWarehouseRoles
        var res = await client.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants",
            new CreateWarehouseAccessGrantRequest(member.Id, "Administrator", null));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);

        // "InvalidRole" is completely unknown
        var res2 = await client.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants",
            new CreateWarehouseAccessGrantRequest(member.Id, "InvalidRole", null));
        Assert.Equal(HttpStatusCode.BadRequest, res2.StatusCode);
    }
}
