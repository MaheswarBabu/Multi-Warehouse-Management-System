using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Warehouse.Web.Contracts;
using Warehouse.Web.Data;
using Warehouse.Web.Domain;
using Warehouse.Web.Services;
using Xunit;

namespace Warehouse.Tests;

// ===========================================================================
// Correction A: Historical Master-Data Preservation Tests
// ===========================================================================

public sealed class FailingMasterDataVersionService : IMasterDataVersionService
{
    public Task AcquireEntityLockAsync(
        string entityType,
        string entityId,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task RecordVersionAsync(
        string entityType,
        string entityId,
        Guid? organizationId,
        Guid? inventoryOwnerId,
        Guid? warehouseId,
        string operation,
        string? businessKey,
        string? businessLabel,
        object? previousState,
        object? newState,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException("Simulated history write failure for atomicity verification.");
    }
}

public sealed class FailingPlatformIdentityAuditService : IPlatformIdentityAuditService
{
    public Task LogUserEventAsync(
        Guid targetUserId,
        string targetUsername,
        string operation,
        object? beforeState,
        object? afterState,
        string? source = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException("Simulated platform identity audit write failure.");
    }
}

public class HistoricalMasterDataPreservationTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public HistoricalMasterDataPreservationTests(TestWebApplicationFactory factory)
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
    public async Task History_Item_Update_Preserves_Previous_Label_Policies_And_Owner_Scope()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"hist_itm_{Guid.NewGuid():N}", DisplayName = "Hist Item Admin" };
        db.PlatformUsers.Add(admin);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var orgRes = await client.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"HistOrg_{Guid.NewGuid():N}"));
        orgRes.EnsureSuccessStatusCode();
        var org = (await orgRes.Content.ReadFromJsonAsync<OrganizationDto>())!;

        var ownerRes = await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/inventory-owners",
            new CreateInventoryOwnerRequest($"OWN-{Guid.NewGuid():N}"[..10], "Hist Owner"));
        ownerRes.EnsureSuccessStatusCode();
        var owner = (await ownerRes.Content.ReadFromJsonAsync<InventoryOwnerDto>())!;

        var createRes = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest("HIST-SKU-1", "Original Item Label", "Old Desc", "EA", "Mandatory", "None", "Mandatory", 180));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var item = (await createRes.Content.ReadFromJsonAsync<ItemDto>())!;

        var updateRes = await client.PutAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items/{item.Id}",
            new UpdateItemRequest("Renamed Item Label", "New Desc", "Optional", "Mandatory", "Optional", 90, true, "Label and policy revision"));
        Assert.Equal(HttpStatusCode.OK, updateRes.StatusCode);

        var versionsRes = await client.GetAsync($"/api/v1/inventory-owners/{owner.Id}/items/{item.Id}/versions");
        Assert.Equal(HttpStatusCode.OK, versionsRes.StatusCode);
        var versions = await versionsRes.Content.ReadFromJsonAsync<List<MasterDataVersionDto>>();

        Assert.NotNull(versions);
        Assert.Equal(2, versions.Count);

        var v1 = versions[0];
        Assert.Equal(1, v1.VersionNumber);
        Assert.Equal("Create", v1.Operation);
        Assert.Equal("HIST-SKU-1", v1.BusinessKey);
        Assert.Equal("Original Item Label", v1.BusinessLabel);
        Assert.Equal(owner.Id, v1.InventoryOwnerId);
        Assert.Equal(org.Id, v1.OrganizationId);
        Assert.Null(v1.PreviousStateJson);
        Assert.Contains("Original Item Label", v1.NewStateJson);

        var v2 = versions[1];
        Assert.Equal(2, v2.VersionNumber);
        Assert.Equal("Update", v2.Operation);
        Assert.Equal("HIST-SKU-1", v2.BusinessKey);
        Assert.Equal("Original Item Label", v2.BusinessLabel);
        Assert.Equal(owner.Id, v2.InventoryOwnerId);
        Assert.Equal(org.Id, v2.OrganizationId);
        Assert.Equal(admin.Id, v2.ActorId);
        Assert.Equal(admin.Username, v2.ActorUsername);
        Assert.Equal("Label and policy revision", v2.Reason);
        Assert.NotNull(v2.PreviousStateJson);
        Assert.NotNull(v2.NewStateJson);

        using var prevDoc = JsonDocument.Parse(v2.PreviousStateJson);
        Assert.Equal("Original Item Label", prevDoc.RootElement.GetProperty("Name").GetString());
        Assert.Equal("HIST-SKU-1", prevDoc.RootElement.GetProperty("Sku").GetString());
        Assert.Equal("Mandatory", prevDoc.RootElement.GetProperty("LotTrackingPolicy").GetString());
        Assert.Equal("None", prevDoc.RootElement.GetProperty("SerialTrackingPolicy").GetString());
        Assert.Equal(180, prevDoc.RootElement.GetProperty("ShelfLifeDays").GetInt32());
        Assert.Equal(owner.Id, prevDoc.RootElement.GetProperty("InventoryOwnerId").GetGuid());

        using var nextDoc = JsonDocument.Parse(v2.NewStateJson);
        Assert.Equal("Renamed Item Label", nextDoc.RootElement.GetProperty("Name").GetString());
        Assert.Equal("Optional", nextDoc.RootElement.GetProperty("LotTrackingPolicy").GetString());
        Assert.Equal("Mandatory", nextDoc.RootElement.GetProperty("SerialTrackingPolicy").GetString());
    }

    [Fact]
    public async Task History_Bin_Update_Preserves_Previous_Label_Attributes_And_Warehouse_Scope()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"hist_bin_{Guid.NewGuid():N}", DisplayName = "Hist Bin Admin" };
        db.PlatformUsers.Add(admin);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var org = (await (await client.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"BinHistOrg_{Guid.NewGuid():N}"))).Content.ReadFromJsonAsync<OrganizationDto>())!;
        var wh = (await (await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/warehouses", new CreateWarehouseRequest($"WH-HB-{Guid.NewGuid():N}"[..10], "Bin Hist WH"))).Content.ReadFromJsonAsync<WarehouseDto>())!;
        var zone = (await (await client.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/zones", new CreateZoneRequest("Z-BIN-HIST", "Bin Hist Zone", "Standard"))).Content.ReadFromJsonAsync<WarehouseZoneDto>())!;

        var binRes = await client.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/bins",
            new CreateBinRequest(zone.Id, "BIN-HIST-01", "A1", "R1", "S1", "P1", "Standard", 100m, 200m));
        Assert.Equal(HttpStatusCode.Created, binRes.StatusCode);
        var bin = (await binRes.Content.ReadFromJsonAsync<WarehouseBinDto>())!;
        Assert.Equal("Z-BIN-HIST", bin.ZoneCode);

        var updRes = await client.PutAsJsonAsync($"/api/v1/warehouses/{wh.Id}/bins/{bin.Id}",
            new UpdateBinRequest("A2", "R2", null, null, "Quarantine", 50m, 100m, true, true, "Converted to hold bin"));
        Assert.Equal(HttpStatusCode.OK, updRes.StatusCode);
        var updatedBin = (await updRes.Content.ReadFromJsonAsync<WarehouseBinDto>())!;
        Assert.Equal("Z-BIN-HIST", updatedBin.ZoneCode);

        var versionsRes = await client.GetAsync($"/api/v1/warehouses/{wh.Id}/bins/{bin.Id}/versions");
        Assert.Equal(HttpStatusCode.OK, versionsRes.StatusCode);
        var versions = await versionsRes.Content.ReadFromJsonAsync<List<MasterDataVersionDto>>();

        Assert.NotNull(versions);
        Assert.Equal(2, versions.Count);

        var v2 = versions[1];
        Assert.Equal("Update", v2.Operation);
        Assert.Equal("BIN-HIST-01", v2.BusinessKey);
        Assert.Equal(wh.Id, v2.WarehouseId);
        Assert.Equal(org.Id, v2.OrganizationId);
        Assert.NotNull(v2.PreviousStateJson);
        Assert.NotNull(v2.NewStateJson);

        using var prev = JsonDocument.Parse(v2.PreviousStateJson);
        Assert.Equal("BIN-HIST-01", prev.RootElement.GetProperty("Code").GetString());
        Assert.Equal(wh.Id, prev.RootElement.GetProperty("WarehouseId").GetGuid());
        Assert.Equal("Z-BIN-HIST", prev.RootElement.GetProperty("ZoneCode").GetString());
        Assert.Equal("Standard", prev.RootElement.GetProperty("BinType").GetString());
        Assert.False(prev.RootElement.GetProperty("IsLocked").GetBoolean());

        using var next = JsonDocument.Parse(v2.NewStateJson);
        Assert.Equal("Z-BIN-HIST", next.RootElement.GetProperty("ZoneCode").GetString());
        Assert.Equal("Quarantine", next.RootElement.GetProperty("BinType").GetString());
        Assert.True(next.RootElement.GetProperty("IsLocked").GetBoolean());
    }

    [Fact]
    public async Task History_Membership_Grant_Assignment_Identifier_And_Conversion_Changes_Preserve_Previous_State()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"h_adm_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var member = new PlatformUser { Id = Guid.NewGuid(), Username = $"h_mbr_{Guid.NewGuid():N}", DisplayName = "Member" };
        db.PlatformUsers.AddRange(admin, member);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var org = (await (await client.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"FullHistOrg_{Guid.NewGuid():N}"))).Content.ReadFromJsonAsync<OrganizationDto>())!;
        var wh = (await (await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/warehouses", new CreateWarehouseRequest($"WH-FH-{Guid.NewGuid():N}"[..10], "Full Hist WH"))).Content.ReadFromJsonAsync<WarehouseDto>())!;
        var owner = (await (await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/inventory-owners", new CreateInventoryOwnerRequest($"OFH-{Guid.NewGuid():N}"[..10], "Full Hist Owner"))).Content.ReadFromJsonAsync<InventoryOwnerDto>())!;

        // 1. Membership Create -> Update
        var mbrCreate = await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships", new CreateMembershipRequest(member.Id, "Operator"));
        Assert.Equal(HttpStatusCode.Created, mbrCreate.StatusCode);
        var mbrDto = (await mbrCreate.Content.ReadFromJsonAsync<OrganizationMembershipDto>())!;

        var mbrUpdate = await client.PutAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships/{member.Id}", new UpdateMembershipRequest("InventoryManager", false));
        Assert.Equal(HttpStatusCode.OK, mbrUpdate.StatusCode);

        // Reactivate membership before creating grant
        var mbrReactivate = await client.PutAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships/{member.Id}", new UpdateMembershipRequest("Operator", true));
        Assert.Equal(HttpStatusCode.OK, mbrReactivate.StatusCode);

        // 2. Grant Create -> Revoke
        var grantCreate = await client.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants", new CreateWarehouseAccessGrantRequest(member.Id, "Operator", null));
        Assert.Equal(HttpStatusCode.Created, grantCreate.StatusCode);
        var grantDto = (await grantCreate.Content.ReadFromJsonAsync<WarehouseAccessGrantDto>())!;

        var grantRevoke = await client.DeleteAsync($"/api/v1/warehouses/{wh.Id}/grants/{member.Id}");
        Assert.Equal(HttpStatusCode.NoContent, grantRevoke.StatusCode);

        // 3. Assignment Create -> Deactivate -> Reactivate
        var assignCreate = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments", new AssignOwnerWarehouseRequest(wh.Id));
        Assert.Equal(HttpStatusCode.Created, assignCreate.StatusCode);
        var assignDto = (await assignCreate.Content.ReadFromJsonAsync<InventoryOwnerWarehouseAssignmentDto>())!;

        var assignDeact = await client.DeleteAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments/{wh.Id}");
        Assert.Equal(HttpStatusCode.NoContent, assignDeact.StatusCode);

        var assignReact = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments", new AssignOwnerWarehouseRequest(wh.Id));
        Assert.Equal(HttpStatusCode.OK, assignReact.StatusCode);

        // 4. Item + Identifier Create -> Delete
        var item = (await (await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest("HIST-SKU-2", "Item Two", null, "EA", null, null, null, null))).Content.ReadFromJsonAsync<ItemDto>())!;
        var idCreate = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/identifiers", new CreateItemIdentifierRequest("EAN13", "5901234123457", "EA"));
        Assert.Equal(HttpStatusCode.Created, idCreate.StatusCode);
        var idDto = (await idCreate.Content.ReadFromJsonAsync<ItemIdentifierDto>())!;

        var idDel = await client.DeleteAsync($"/api/v1/items/{item.Id}/identifiers/{idDto.Id}");
        Assert.Equal(HttpStatusCode.NoContent, idDel.StatusCode);

        // 5. UOM Conversion Create -> Update
        var convCreate = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions", new CreateItemUomConversionRequest("BOX", "EA", 12m));
        Assert.Equal(HttpStatusCode.Created, convCreate.StatusCode);
        var convDto = (await convCreate.Content.ReadFromJsonAsync<ItemUomConversionDto>())!;

        var convUpd = await client.PutAsJsonAsync($"/api/v1/items/{item.Id}/conversions/{convDto.Id}", new UpdateItemUomConversionRequest(24m, true, "Pack size changed"));
        Assert.Equal(HttpStatusCode.OK, convUpd.StatusCode);

        // Verify all history via /api/v1/history/master-data (parsing PostgreSQL jsonb)
        var mbrHist = await (await client.GetAsync($"/api/v1/history/master-data?organizationId={org.Id}&entityType=OrganizationMembership&entityId={mbrDto.Id}")).Content.ReadFromJsonAsync<PagedResult<MasterDataVersionDto>>();
        Assert.NotNull(mbrHist);
        Assert.Equal(3, mbrHist.TotalCount);
        var mbrDeact = mbrHist.Items.First(v => v.Operation == "Deactivate");
        using (var prevMbr = JsonDocument.Parse(mbrDeact.PreviousStateJson!))
        using (var newMbr = JsonDocument.Parse(mbrDeact.NewStateJson!))
        {
            Assert.Equal("Operator", prevMbr.RootElement.GetProperty("Role").GetString());
            Assert.True(prevMbr.RootElement.GetProperty("IsActive").GetBoolean());
            Assert.Equal("InventoryManager", newMbr.RootElement.GetProperty("Role").GetString());
            Assert.False(newMbr.RootElement.GetProperty("IsActive").GetBoolean());
        }

        var grantHist = await (await client.GetAsync($"/api/v1/history/master-data?organizationId={org.Id}&warehouseId={wh.Id}&entityType=WarehouseAccessGrant&entityId={grantDto.Id}")).Content.ReadFromJsonAsync<PagedResult<MasterDataVersionDto>>();
        Assert.NotNull(grantHist);
        Assert.Equal(2, grantHist.TotalCount);
        var revokeVer = grantHist.Items.First(v => v.Operation == "Revoke");
        using (var prevGrant = JsonDocument.Parse(revokeVer.PreviousStateJson!))
        using (var newGrant = JsonDocument.Parse(revokeVer.NewStateJson!))
        {
            Assert.True(prevGrant.RootElement.GetProperty("IsActive").GetBoolean());
            Assert.Equal(member.Id, prevGrant.RootElement.GetProperty("UserId").GetGuid());
            Assert.Equal("Operator", prevGrant.RootElement.GetProperty("GrantedRole").GetString());
            Assert.False(newGrant.RootElement.GetProperty("IsActive").GetBoolean());
        }

        var assignHist = await (await client.GetAsync($"/api/v1/history/master-data?organizationId={org.Id}&entityType=InventoryOwnerWarehouseAssignment&entityId={assignDto.Id}")).Content.ReadFromJsonAsync<PagedResult<MasterDataVersionDto>>();
        Assert.NotNull(assignHist);
        Assert.Equal(3, assignHist.TotalCount);
        var deactVer = assignHist.Items.First(v => v.Operation == "Deactivate");
        Assert.Equal(owner.Id, deactVer.InventoryOwnerId);
        Assert.Equal(wh.Id, deactVer.WarehouseId);
        using (var prevAssign = JsonDocument.Parse(deactVer.PreviousStateJson!))
        {
            Assert.True(prevAssign.RootElement.GetProperty("IsActive").GetBoolean());
            Assert.Equal(owner.Id, prevAssign.RootElement.GetProperty("InventoryOwnerId").GetGuid());
            Assert.Equal(wh.Id, prevAssign.RootElement.GetProperty("WarehouseId").GetGuid());
        }

        var idHist = await (await client.GetAsync($"/api/v1/history/master-data?organizationId={org.Id}&entityType=ItemIdentifier&entityId={idDto.Id}")).Content.ReadFromJsonAsync<PagedResult<MasterDataVersionDto>>();
        Assert.NotNull(idHist);
        Assert.Equal(2, idHist.TotalCount);
        var delVer = idHist.Items.First(v => v.Operation == "Delete");
        Assert.Null(delVer.NewStateJson);
        using (var prevId = JsonDocument.Parse(delVer.PreviousStateJson!))
        {
            Assert.Equal("5901234123457", prevId.RootElement.GetProperty("Value").GetString());
            Assert.Equal("HIST-SKU-2", prevId.RootElement.GetProperty("ItemSku").GetString());
        }

        var convHist = await (await client.GetAsync($"/api/v1/history/master-data?organizationId={org.Id}&entityType=ItemUomConversion&entityId={convDto.Id}")).Content.ReadFromJsonAsync<PagedResult<MasterDataVersionDto>>();
        Assert.NotNull(convHist);
        Assert.Equal(2, convHist.TotalCount);
        var updConvVer = convHist.Items.First(v => v.Operation == "Update");
        using (var prevConv = JsonDocument.Parse(updConvVer.PreviousStateJson!))
        using (var newConv = JsonDocument.Parse(updConvVer.NewStateJson!))
        {
            Assert.Equal(12m, prevConv.RootElement.GetProperty("Multiplier").GetDecimal());
            Assert.Equal(24m, newConv.RootElement.GetProperty("Multiplier").GetDecimal());
        }
    }

    [Fact]
    public async Task History_Unauthorized_Users_Cannot_Read_Other_Org_Or_Warehouse_History()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var adminA = new PlatformUser { Id = Guid.NewGuid(), Username = $"ha_adm_{Guid.NewGuid():N}", DisplayName = "Admin A" };
        var clerkA = new PlatformUser { Id = Guid.NewGuid(), Username = $"ha_clk_{Guid.NewGuid():N}", DisplayName = "Clerk A" };
        var foreignB = new PlatformUser { Id = Guid.NewGuid(), Username = $"hb_fgn_{Guid.NewGuid():N}", DisplayName = "Foreign B" };
        db.PlatformUsers.AddRange(adminA, clerkA, foreignB);
        await db.SaveChangesAsync();

        var clientA = CreateUserClient(adminA.Id);
        var clerkClient = CreateUserClient(clerkA.Id);
        var clientB = CreateUserClient(foreignB.Id);

        var orgA = (await (await clientA.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"HistSecOrgA_{Guid.NewGuid():N}"))).Content.ReadFromJsonAsync<OrganizationDto>())!;
        await clientB.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"HistSecOrgB_{Guid.NewGuid():N}"));

        await clientA.PostAsJsonAsync($"/api/v1/organizations/{orgA.Id}/memberships", new CreateMembershipRequest(clerkA.Id, "Operator"));
        var wh1 = (await (await clientA.PostAsJsonAsync($"/api/v1/organizations/{orgA.Id}/warehouses", new CreateWarehouseRequest($"WH-HS1-{Guid.NewGuid():N}"[..10], "WH1"))).Content.ReadFromJsonAsync<WarehouseDto>())!;
        var wh2 = (await (await clientA.PostAsJsonAsync($"/api/v1/organizations/{orgA.Id}/warehouses", new CreateWarehouseRequest($"WH-HS2-{Guid.NewGuid():N}"[..10], "WH2"))).Content.ReadFromJsonAsync<WarehouseDto>())!;
        await clientA.PostAsJsonAsync($"/api/v1/warehouses/{wh1.Id}/grants", new CreateWarehouseAccessGrantRequest(clerkA.Id, "Operator", null));

        var ownerA = (await (await clientA.PostAsJsonAsync($"/api/v1/organizations/{orgA.Id}/inventory-owners", new CreateInventoryOwnerRequest($"OHS-{Guid.NewGuid():N}"[..10], "Owner HS"))).Content.ReadFromJsonAsync<InventoryOwnerDto>())!;
        var item = (await (await clientA.PostAsJsonAsync($"/api/v1/inventory-owners/{ownerA.Id}/items", new CreateItemRequest("SEC-SKU", "Sec Item", null, "EA", null, null, null, null))).Content.ReadFromJsonAsync<ItemDto>())!;
        var bin2 = (await (await clientA.PostAsJsonAsync($"/api/v1/warehouses/{wh2.Id}/bins", new CreateBinRequest(null, "B2", null, null, null, null, "Standard", null, null))).Content.ReadFromJsonAsync<WarehouseBinDto>())!;

        // Cross-org denial on history, item versions, bin versions
        Assert.Equal(HttpStatusCode.Forbidden, (await clientB.GetAsync($"/api/v1/history/master-data?organizationId={orgA.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientB.GetAsync($"/api/v1/inventory-owners/{ownerA.Id}/items/{item.Id}/versions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientB.GetAsync($"/api/v1/warehouses/{wh1.Id}/bins/{bin2.Id}/versions")).StatusCode);

        // Same-org clerk without grant to wh2 cannot read wh2 history or bin2 versions
        Assert.Equal(HttpStatusCode.Forbidden, (await clerkClient.GetAsync($"/api/v1/history/master-data?organizationId={orgA.Id}&warehouseId={wh2.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clerkClient.GetAsync($"/api/v1/warehouses/{wh2.Id}/bins/{bin2.Id}/versions")).StatusCode);

        // Even org-level history without warehouseId filters out ungranted wh2 records for clerkA
        var clerkOrgHist = await (await clerkClient.GetAsync($"/api/v1/history/master-data?organizationId={orgA.Id}")).Content.ReadFromJsonAsync<PagedResult<MasterDataVersionDto>>();
        Assert.NotNull(clerkOrgHist);
        Assert.DoesNotContain(clerkOrgHist.Items, v => v.WarehouseId == wh2.Id);
    }

    [Fact]
    public async Task History_Failed_Mutation_Leaves_No_Orphaned_History_And_Failed_History_Rolls_Back_Mutation()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"h_tx_{Guid.NewGuid():N}", DisplayName = "TX Admin" };
        db.PlatformUsers.Add(admin);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var org = (await (await client.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"HistTxOrg_{Guid.NewGuid():N}"))).Content.ReadFromJsonAsync<OrganizationDto>())!;
        var owner = (await (await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/inventory-owners", new CreateInventoryOwnerRequest($"OTX-{Guid.NewGuid():N}"[..10], "TX Owner"))).Content.ReadFromJsonAsync<InventoryOwnerDto>())!;

        // 1. Failed mutation (negative shelf life) leaves zero history rows
        var badSku = $"BAD-{Guid.NewGuid():N}"[..10];
        var badRes = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest(badSku, "Bad Item", null, "EA", null, null, null, -5));
        Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);

        var orphanCount = await db.MasterDataVersions.CountAsync(v => v.OrganizationId == org.Id && v.BusinessKey == badSku);
        Assert.Equal(0, orphanCount);

        // 2. Failed history write rolls back business mutation atomically
        var failingFactory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IMasterDataVersionService>();
            services.AddScoped<IMasterDataVersionService, FailingMasterDataVersionService>();
        }));
        var failingClient = failingFactory.CreateClient();
        failingClient.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, admin.Id.ToString());

        var rollbackSku = $"RBK-{Guid.NewGuid():N}"[..10];
        var failRes = await failingClient.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest(rollbackSku, "Should Rollback", null, "EA", null, null, null, 10));
        Assert.Equal(HttpStatusCode.InternalServerError, failRes.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        Assert.False(await verifyDb.Items.AnyAsync(i => i.InventoryOwnerId == owner.Id && i.Sku == rollbackSku));
    }

    [Fact]
    public async Task History_And_Audit_Records_Are_Immutable_At_EF_And_PostgreSQL_Levels()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"imm_{Guid.NewGuid():N}", DisplayName = "Immutable Admin" };
        db.PlatformUsers.Add(admin);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var org = (await (await client.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"ImmOrg_{Guid.NewGuid():N}"))).Content.ReadFromJsonAsync<OrganizationDto>())!;

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var ver = await verifyDb.MasterDataVersions.FirstAsync(v => v.OrganizationId == org.Id && v.EntityType == "Organization");
        ver.Reason = "Tampered";
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await verifyDb.SaveChangesAsync());

        // Reset tracker and test PostgreSQL trigger enforcement directly
        verifyDb.ChangeTracker.Clear();
        await Assert.ThrowsAsync<Npgsql.PostgresException>(async () =>
            await verifyDb.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM master_data_versions WHERE \"Id\" = {ver.Id}"));
    }
}

// ===========================================================================
// Correction B: UOM Precision, Scale Validation & Remainder Safety Tests
// ===========================================================================

public class UomRemainderAndPrecisionTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public UomRemainderAndPrecisionTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private HttpClient CreateUserClient(Guid userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.ToString());
        return client;
    }

    private async Task<(Guid ownerId, Guid itemId, HttpClient client)> SeedItemAsync(string baseUom = "EA")
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"uomp_{Guid.NewGuid():N}", DisplayName = "UOM Admin" };
        db.PlatformUsers.Add(admin);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var org = (await (await client.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"UomPrecOrg_{Guid.NewGuid():N}"))).Content.ReadFromJsonAsync<OrganizationDto>())!;
        var owner = (await (await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/inventory-owners", new CreateInventoryOwnerRequest($"OUP-{Guid.NewGuid():N}"[..10], "UOM Prec Owner"))).Content.ReadFromJsonAsync<InventoryOwnerDto>())!;
        var item = (await (await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest($"UP-{Guid.NewGuid():N}"[..10], "UOM Precision Item", null, baseUom, null, null, null, null))).Content.ReadFromJsonAsync<ItemDto>())!;

        return (owner.Id, item.Id, client);
    }

    [Fact]
    public async Task Uom_Exact_And_Zero_Conversions_Report_Exact_Without_Rounding()
    {
        var (_, itemId, client) = await SeedItemAsync("EA");
        await client.PostAsJsonAsync($"/api/v1/items/{itemId}/conversions", new CreateItemUomConversionRequest("BOX", "EA", 12m));

        var directRes = await client.PostAsJsonAsync($"/api/v1/items/{itemId}/convert", new ConvertQuantityRequest(5m, "BOX", "EA"));
        Assert.Equal(HttpStatusCode.OK, directRes.StatusCode);
        var direct = (await directRes.Content.ReadFromJsonAsync<ConvertQuantityResponse>())!;
        Assert.Equal(60m, direct.ConvertedQuantity);
        Assert.True(direct.IsExact);
        Assert.False(direct.WasRounded);
        Assert.Equal("Exact", direct.RoundingMode);
        Assert.Equal(0m, direct.RemainderOrDifference);

        var zeroRes = await client.PostAsJsonAsync($"/api/v1/items/{itemId}/convert", new ConvertQuantityRequest(0m, "EA", "BOX"));
        Assert.Equal(HttpStatusCode.OK, zeroRes.StatusCode);
        var zero = (await zeroRes.Content.ReadFromJsonAsync<ConvertQuantityResponse>())!;
        Assert.Equal(0m, zero.ConvertedQuantity);
        Assert.True(zero.IsExact);
        Assert.False(zero.WasRounded);
        Assert.Equal(0m, zero.RemainderOrDifference);
    }

    [Fact]
    public async Task Uom_Repeating_Decimal_And_RoundTrip_Report_Rounding_And_Exact_Loss()
    {
        var (_, itemId, client) = await SeedItemAsync("EA");
        await client.PostAsJsonAsync($"/api/v1/items/{itemId}/conversions", new CreateItemUomConversionRequest("BOX", "EA", 12m));

        // Step 1: 1 EA -> BOX (1/12 = 0.0833333... -> 0.083333 BOX)
        var step1Res = await client.PostAsJsonAsync($"/api/v1/items/{itemId}/convert", new ConvertQuantityRequest(1m, "EA", "BOX"));
        Assert.Equal(HttpStatusCode.OK, step1Res.StatusCode);
        var step1 = (await step1Res.Content.ReadFromJsonAsync<ConvertQuantityResponse>())!;

        Assert.Equal(0.083333m, step1.ConvertedQuantity);
        Assert.Equal(6, step1.PrecisionScale);
        Assert.True(step1.WasRounded);
        Assert.False(step1.IsExact);
        Assert.Equal("AwayFromZero", step1.RoundingMode);
        Assert.Equal(0.000004m, step1.RemainderOrDifference);
        Assert.Equal("EA", step1.RemainderUnit);

        // Step 2: 0.083333 BOX -> EA = 0.999996 EA (proves exact source of 0.000004 EA round-trip loss)
        var step2Res = await client.PostAsJsonAsync($"/api/v1/items/{itemId}/convert", new ConvertQuantityRequest(step1.ConvertedQuantity, "BOX", "EA"));
        Assert.Equal(HttpStatusCode.OK, step2Res.StatusCode);
        var step2 = (await step2Res.Content.ReadFromJsonAsync<ConvertQuantityResponse>())!;

        Assert.Equal(0.999996m, step2.ConvertedQuantity);
        Assert.Equal(1m - step2.ConvertedQuantity, step1.RemainderOrDifference);
    }

    [Fact]
    public async Task Uom_Negative_Quantity_And_Invalid_Or_Excessive_Precision_Factors_Rejected()
    {
        var (_, itemId, client) = await SeedItemAsync("EA");

        // Zero & negative factors rejected
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/v1/items/{itemId}/conversions", new CreateItemUomConversionRequest("BOX", "EA", 0m))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/v1/items/{itemId}/conversions", new CreateItemUomConversionRequest("BOX", "EA", -2m))).StatusCode);

        // Excessive scale (> 6 decimal places for numeric(18,6)) rejected
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/v1/items/{itemId}/conversions", new CreateItemUomConversionRequest("TINY", "EA", 0.0000001m))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/v1/items/{itemId}/conversions", new CreateItemUomConversionRequest("PREC", "EA", 1.1234567m))).StatusCode);

        // Exactly 6 decimal places succeeds and persists without rounding in PostgreSQL numeric(18,6)
        var valid6dpRes = await client.PostAsJsonAsync($"/api/v1/items/{itemId}/conversions", new CreateItemUomConversionRequest("PACK6", "EA", 12.345678m));
        Assert.Equal(HttpStatusCode.Created, valid6dpRes.StatusCode);
        var createdConv = (await valid6dpRes.Content.ReadFromJsonAsync<ItemUomConversionDto>())!;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var persisted = await db.ItemUomConversions.AsNoTracking().FirstAsync(c => c.Id == createdConv.Id);
        Assert.Equal(12.345678m, persisted.Multiplier);

        // Negative input quantity rejected at /convert
        var negConvert = await client.PostAsJsonAsync($"/api/v1/items/{itemId}/convert", new ConvertQuantityRequest(-1m, "PACK6", "EA"));
        Assert.Equal(HttpStatusCode.BadRequest, negConvert.StatusCode);

        // Very small quantity that rounds to 0 at 6dp must NOT report exact
        var tinyRes = await client.PostAsJsonAsync($"/api/v1/items/{itemId}/convert", new ConvertQuantityRequest(0.000001m, "EA", "PACK6"));
        Assert.Equal(HttpStatusCode.OK, tinyRes.StatusCode);
        var tiny = (await tinyRes.Content.ReadFromJsonAsync<ConvertQuantityResponse>())!;
        Assert.Equal(0m, tiny.ConvertedQuantity);
        Assert.True(tiny.WasRounded);
        Assert.False(tiny.IsExact);
        Assert.Equal(0.000001m, tiny.RemainderOrDifference);
        Assert.Equal("EA", tiny.RemainderUnit);
    }
}

// ===========================================================================
// Correction C: Platform User Creation Audit Tests
// ===========================================================================

public class PlatformIdentityAuditTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public PlatformIdentityAuditTests(TestWebApplicationFactory factory)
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
    public async Task IdentityAudit_User_Creation_Records_Atomic_Audit_Without_Secrets_And_Blocks_Unauthorized_Access()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var adminA = new PlatformUser { Id = Guid.NewGuid(), Username = $"ida_{Guid.NewGuid():N}", DisplayName = "Admin A", IsPlatformAdmin = true };
        var adminB = new PlatformUser { Id = Guid.NewGuid(), Username = $"idb_{Guid.NewGuid():N}", DisplayName = "Admin B" };
        var opA = new PlatformUser { Id = Guid.NewGuid(), Username = $"idop_{Guid.NewGuid():N}", DisplayName = "Op A" };
        var orgA = new Organization { Id = Guid.NewGuid(), Name = $"IdOrgA_{Guid.NewGuid():N}", IsActive = true };
        var orgB = new Organization { Id = Guid.NewGuid(), Name = $"IdOrgB_{Guid.NewGuid():N}", IsActive = true };

        db.PlatformUsers.AddRange(adminA, adminB, opA);
        db.Organizations.AddRange(orgA, orgB);
        db.OrganizationMemberships.AddRange(
            new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = adminA.Id, Role = "Administrator", IsActive = true },
            new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = opA.Id, Role = "Operator", IsActive = true },
            new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgB.Id, UserId = adminB.Id, Role = "Administrator", IsActive = true }
        );
        await db.SaveChangesAsync();

        var clientA = CreateUserClient(adminA.Id);
        var clientB = CreateUserClient(adminB.Id);
        var opClient = CreateUserClient(opA.Id);
        var unauthClient = _factory.CreateClient();

        var targetUsername = $"new_audited_{Guid.NewGuid():N}";
        var createRes = await clientA.PostAsJsonAsync("/api/v1/users",
            new CreatePlatformUserRequest(targetUsername, "New Audited User", "audit@example.com", "Onboarding new operator"));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var created = (await createRes.Content.ReadFromJsonAsync<PlatformUserDto>())!;

        // Admin A can retrieve the identity audit record
        var auditRes = await clientA.GetAsync($"/api/v1/audit/identity?targetUserId={created.Id}");
        Assert.Equal(HttpStatusCode.OK, auditRes.StatusCode);
        var logs = (await auditRes.Content.ReadFromJsonAsync<PagedResult<PlatformIdentityAuditLogDto>>())!;
        Assert.Equal(1, logs.TotalCount);

        var entry = logs.Items[0];
        Assert.Equal(adminA.Id, entry.ActorId);
        Assert.Equal(adminA.Username, entry.ActorUsername);
        Assert.Equal(created.Id, entry.TargetUserId);
        Assert.Equal(targetUsername, entry.TargetUsername);
        Assert.Equal("CreatePlatformUser", entry.Operation);
        Assert.Equal("POST /api/v1/users", entry.Source);
        Assert.Equal("Onboarding new operator", entry.Reason);
        Assert.Null(entry.BeforeStateJson);
        Assert.Contains(targetUsername, entry.AfterStateJson);
        Assert.DoesNotContain("password", entry.AfterStateJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", entry.AfterStateJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", entry.AfterStateJson, StringComparison.OrdinalIgnoreCase);

        // Unauthorized callers cannot retrieve identity audit logs
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.GetAsync("/api/v1/audit/identity")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await opClient.GetAsync("/api/v1/audit/identity")).StatusCode);

        // Unrelated Org B Admin cannot see Admin A's standalone user creation log
        var crossOrgLogs = await (await clientB.GetAsync($"/api/v1/audit/identity?targetUserId={created.Id}")).Content.ReadFromJsonAsync<PagedResult<PlatformIdentityAuditLogDto>>();
        Assert.NotNull(crossOrgLogs);
        Assert.Empty(crossOrgLogs.Items);
    }

    [Fact]
    public async Task IdentityAudit_Failed_User_Creation_Or_Failed_Audit_Leaves_No_Partial_State()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"idfail_{Guid.NewGuid():N}", DisplayName = "Fail Admin", IsPlatformAdmin = true };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"IdFailOrg_{Guid.NewGuid():N}", IsActive = true };
        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.OrganizationMemberships.Add(new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true });
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);

        // Invalid request (blank username) creates 0 audit rows
        var badRes = await client.PostAsJsonAsync("/api/v1/users", new CreatePlatformUserRequest("  ", "Blank", null));
        Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
        Assert.Equal(0, await db.PlatformIdentityAuditLogs.CountAsync(l => l.ActorId == admin.Id));

        // Failed audit write rolls back PlatformUser creation atomically
        var failingFactory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPlatformIdentityAuditService>();
            services.AddScoped<IPlatformIdentityAuditService, FailingPlatformIdentityAuditService>();
        }));
        var failingClient = failingFactory.CreateClient();
        failingClient.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, admin.Id.ToString());

        var rbUsername = $"rb_usr_{Guid.NewGuid():N}";
        var failRes = await failingClient.PostAsJsonAsync("/api/v1/users", new CreatePlatformUserRequest(rbUsername, "Rollback User", null));
        Assert.Equal(HttpStatusCode.InternalServerError, failRes.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        Assert.False(await verifyDb.PlatformUsers.AnyAsync(u => u.Username == rbUsername));
    }
}

// ===========================================================================
// Correction D: Missing P01/V01 Endpoint Coverage & Role Matrix Tests
// ===========================================================================

public class P01EndpointCoverageTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public P01EndpointCoverageTests(TestWebApplicationFactory factory)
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
    public async Task V01_Bin_Reads_List_Endpoints_And_Role_Restrictions_Are_Enforced()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"v01_adm_{Guid.NewGuid():N}", DisplayName = "V01 Admin" };
        var viewer = new PlatformUser { Id = Guid.NewGuid(), Username = $"v01_vwr_{Guid.NewGuid():N}", DisplayName = "V01 Viewer" };
        var foreign = new PlatformUser { Id = Guid.NewGuid(), Username = $"v01_fgn_{Guid.NewGuid():N}", DisplayName = "V01 Foreign" };
        db.PlatformUsers.AddRange(admin, viewer, foreign);
        await db.SaveChangesAsync();

        var adminClient = CreateUserClient(admin.Id);
        var viewerClient = CreateUserClient(viewer.Id);
        var foreignClient = CreateUserClient(foreign.Id);

        var org = (await (await adminClient.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"V01Org_{Guid.NewGuid():N}"))).Content.ReadFromJsonAsync<OrganizationDto>())!;
        await foreignClient.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"V01Fgn_{Guid.NewGuid():N}"));

        await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships", new CreateMembershipRequest(viewer.Id, "Viewer"));

        var wh1 = (await (await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/warehouses", new CreateWarehouseRequest($"WH-V1-{Guid.NewGuid():N}"[..10], "WH V1"))).Content.ReadFromJsonAsync<WarehouseDto>())!;
        var wh2 = (await (await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/warehouses", new CreateWarehouseRequest($"WH-V2-{Guid.NewGuid():N}"[..10], "WH V2"))).Content.ReadFromJsonAsync<WarehouseDto>())!;
        await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh1.Id}/grants", new CreateWarehouseAccessGrantRequest(viewer.Id, "Viewer", null));

        var zone = (await (await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh1.Id}/zones", new CreateZoneRequest("Z1", "Zone 1", "Pick"))).Content.ReadFromJsonAsync<WarehouseZoneDto>())!;
        var bin = (await (await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh1.Id}/bins", new CreateBinRequest(zone.Id, "B-READ-1", "A1", "R1", "S1", "P1", "Pick", 10m, 20m))).Content.ReadFromJsonAsync<WarehouseBinDto>())!;

        var owner = (await (await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/inventory-owners", new CreateInventoryOwnerRequest($"OV1-{Guid.NewGuid():N}"[..10], "Owner V1"))).Content.ReadFromJsonAsync<InventoryOwnerDto>())!;
        var item = (await (await adminClient.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items", new CreateItemRequest("V01-SKU", "V01 Item", null, "EA", null, null, null, null))).Content.ReadFromJsonAsync<ItemDto>())!;
        await adminClient.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions", new CreateItemUomConversionRequest("BOX", "EA", 10m));
        await adminClient.PostAsJsonAsync($"/api/v1/items/{item.Id}/identifiers", new CreateItemIdentifierRequest("SKU_ALT", "ALT-1", "EA"));

        // Authorized bin reads (GET list and GET single)
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync($"/api/v1/warehouses/{wh1.Id}/bins")).StatusCode);
        var binGetRes = await viewerClient.GetAsync($"/api/v1/warehouses/{wh1.Id}/bins/{bin.Id}");
        Assert.Equal(HttpStatusCode.OK, binGetRes.StatusCode);
        var binDto = (await binGetRes.Content.ReadFromJsonAsync<WarehouseBinDto>())!;
        Assert.Equal("B-READ-1", binDto.Code);

        // Cross-site and cross-org bin read/update denial
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync($"/api/v1/warehouses/{wh2.Id}/bins")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignClient.GetAsync($"/api/v1/warehouses/{wh1.Id}/bins/{bin.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PutAsJsonAsync($"/api/v1/warehouses/{wh1.Id}/bins/{bin.Id}", new UpdateBinRequest(null, null, null, null, null, null, null, null, true, null))).StatusCode);

        // Authorized list endpoints + non-Admin warehouse filtering
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync("/api/v1/organizations")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync($"/api/v1/organizations/{org.Id}/memberships")).StatusCode);
        var viewerWhList = await (await viewerClient.GetAsync($"/api/v1/organizations/{org.Id}/warehouses")).Content.ReadFromJsonAsync<List<WarehouseDto>>();
        Assert.NotNull(viewerWhList);
        Assert.Contains(viewerWhList, w => w.Id == wh1.Id);
        Assert.DoesNotContain(viewerWhList, w => w.Id == wh2.Id); // non-Admin sees only granted warehouses

        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync($"/api/v1/warehouses/{wh1.Id}/grants")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync($"/api/v1/warehouses/{wh1.Id}/grants")).StatusCode); // requires WarehouseAdmin
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync($"/api/v1/warehouses/{wh1.Id}/zones")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync($"/api/v1/organizations/{org.Id}/inventory-owners")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync($"/api/v1/inventory-owners/{owner.Id}/items")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync($"/api/v1/items/{item.Id}/conversions")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync($"/api/v1/items/{item.Id}/identifiers")).StatusCode);

        // Cross-org list denials
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignClient.GetAsync($"/api/v1/organizations/{org.Id}/memberships")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignClient.GetAsync($"/api/v1/organizations/{org.Id}/warehouses")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignClient.GetAsync($"/api/v1/warehouses/{wh1.Id}/zones")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignClient.GetAsync($"/api/v1/organizations/{org.Id}/inventory-owners")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignClient.GetAsync($"/api/v1/inventory-owners/{owner.Id}/items")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignClient.GetAsync($"/api/v1/items/{item.Id}/conversions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignClient.GetAsync($"/api/v1/items/{item.Id}/identifiers")).StatusCode);

        // Read-only Viewer cannot create/update items, conversions, identifiers, or memberships
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items", new CreateItemRequest("NO-PERM", "No", null, "EA", null, null, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PutAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items/{item.Id}", new UpdateItemRequest("No", null, null, null, null, null, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions", new CreateItemUomConversionRequest("CASE", "EA", 24m))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PostAsJsonAsync($"/api/v1/items/{item.Id}/identifiers", new CreateItemIdentifierRequest("EAN13", "999", null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PutAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships/{viewer.Id}", new UpdateMembershipRequest("Administrator", true))).StatusCode);
    }
}


// ===========================================================================
// Final Security & Concurrency Corrections Tests
// ===========================================================================

public class PlatformAdminPrivilegeSeparationTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public PlatformAdminPrivilegeSeparationTests(TestWebApplicationFactory factory)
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
    public async Task OrgCreation_Does_Not_Grant_Viewer_Operator_Or_OrgAdmin_Global_User_Creation_Rights()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var platformAdmin = new PlatformUser { Id = Guid.NewGuid(), Username = $"plat_{Guid.NewGuid():N}", DisplayName = "Platform Admin", IsPlatformAdmin = true };
        var orgAdmin = new PlatformUser { Id = Guid.NewGuid(), Username = $"orgadm_{Guid.NewGuid():N}", DisplayName = "Org Admin Only", IsPlatformAdmin = false };
        var opUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"op_{Guid.NewGuid():N}", DisplayName = "Operator" };
        var viewerUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"vwr_{Guid.NewGuid():N}", DisplayName = "Viewer" };
        db.PlatformUsers.AddRange(platformAdmin, orgAdmin, opUser, viewerUser);
        await db.SaveChangesAsync();

        var platClient = CreateUserClient(platformAdmin.Id);
        var orgAdminClient = CreateUserClient(orgAdmin.Id);
        var opClient = CreateUserClient(opUser.Id);
        var viewerClient = CreateUserClient(viewerUser.Id);

        // Legitimate org creation & org admin workflow still works for orgAdmin
        var orgRes = await orgAdminClient.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"LegitOrg_{Guid.NewGuid():N}"));
        Assert.Equal(HttpStatusCode.Created, orgRes.StatusCode);
        var legitOrg = (await orgRes.Content.ReadFromJsonAsync<OrganizationDto>())!;

        Assert.Equal(HttpStatusCode.Created, (await orgAdminClient.PostAsJsonAsync($"/api/v1/organizations/{legitOrg.Id}/memberships", new CreateMembershipRequest(opUser.Id, "Operator"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await orgAdminClient.PostAsJsonAsync($"/api/v1/organizations/{legitOrg.Id}/memberships", new CreateMembershipRequest(viewerUser.Id, "Viewer"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await orgAdminClient.PostAsJsonAsync($"/api/v1/organizations/{legitOrg.Id}/warehouses", new CreateWarehouseRequest($"WH-LG-{Guid.NewGuid():N}"[..10], "Legit WH"))).StatusCode);

        // Organization Administrator without IsPlatformAdmin cannot create global users
        Assert.Equal(HttpStatusCode.Forbidden, (await orgAdminClient.PostAsJsonAsync("/api/v1/users",
            new CreatePlatformUserRequest($"blocked_oa_{Guid.NewGuid():N}", "Blocked", null))).StatusCode);

        // Viewer creates a self-registered organization -> gets 201 on org, STILL 403 on POST /users
        var viewerSelfOrgRes = await viewerClient.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"SelfVwr_{Guid.NewGuid():N}"));
        Assert.Equal(HttpStatusCode.Created, viewerSelfOrgRes.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PostAsJsonAsync("/api/v1/users",
            new CreatePlatformUserRequest($"blocked_vw_{Guid.NewGuid():N}", "Blocked", null))).StatusCode);

        // Operator creates a self-registered organization -> gets 201 on org, STILL 403 on POST /users
        var opSelfOrgRes = await opClient.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"SelfOp_{Guid.NewGuid():N}"));
        Assert.Equal(HttpStatusCode.Created, opSelfOrgRes.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await opClient.PostAsJsonAsync("/api/v1/users",
            new CreatePlatformUserRequest($"blocked_op_{Guid.NewGuid():N}", "Blocked", null))).StatusCode);

        // Cross-org access remains denied even after self-org creation (platformAdmin is not a member of legitOrg)
        Assert.Equal(HttpStatusCode.Forbidden, (await platClient.GetAsync($"/api/v1/organizations/{legitOrg.Id}/warehouses")).StatusCode);

        // Authorized platform-level administrator CAN create global users, and new users do not inherit platform admin
        var createdUsername = $"plat_created_{Guid.NewGuid():N}";
        var platCreateRes = await platClient.PostAsJsonAsync("/api/v1/users",
            new CreatePlatformUserRequest(createdUsername, "Created By Platform Admin", "created@example.com"));
        Assert.Equal(HttpStatusCode.Created, platCreateRes.StatusCode);
        var createdDto = (await platCreateRes.Content.ReadFromJsonAsync<PlatformUserDto>())!;

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var createdEntity = await verifyDb.PlatformUsers.AsNoTracking().FirstAsync(u => u.Id == createdDto.Id);
        Assert.False(createdEntity.IsPlatformAdmin);
    }
}

public class VersionConcurrencyTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public VersionConcurrencyTests(TestWebApplicationFactory factory)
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
    public async Task History_Concurrent_Updates_To_Same_Entity_Produce_Sequential_Versions_Without_500_And_Independent_Entities_Proceed()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"conc_adm_{Guid.NewGuid():N}", DisplayName = "Concurrent Admin" };
        db.PlatformUsers.Add(admin);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var org = (await (await client.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"ConcOrg_{Guid.NewGuid():N}"))).Content.ReadFromJsonAsync<OrganizationDto>())!;
        var owner = (await (await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/inventory-owners", new CreateInventoryOwnerRequest($"OCN-{Guid.NewGuid():N}"[..10], "Conc Owner"))).Content.ReadFromJsonAsync<InventoryOwnerDto>())!;

        var itemA = (await (await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest("CONC-A", "Item A Initial", null, "EA", null, null, null, 30))).Content.ReadFromJsonAsync<ItemDto>())!;
        var itemB = (await (await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest("CONC-B", "Item B Initial", null, "EA", null, null, null, 30))).Content.ReadFromJsonAsync<ItemDto>())!;

        // 1. Concurrent updates to the SAME item A (6 parallel updates) + 1 invalid request
        var updateTasks = Enumerable.Range(1, 6).Select(i =>
        {
            var c = CreateUserClient(admin.Id);
            return c.PutAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items/{itemA.Id}",
                new UpdateItemRequest($"Item A Concurrent {i}", null, null, null, null, 30 + i, true, $"Update {i}"));
        }).ToList();

        var badClient = CreateUserClient(admin.Id);
        var badTask = badClient.PutAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items/{itemA.Id}",
            new UpdateItemRequest("Should Fail", null, null, null, null, -5, true, "Invalid negative shelf life"));

        // Concurrent updates to an independent item B
        var itemBTask = CreateUserClient(admin.Id).PutAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items/{itemB.Id}",
            new UpdateItemRequest("Item B Updated", null, null, null, null, 60, true, "Independent update"));

        var responses = await Task.WhenAll(updateTasks);
        var badResponse = await badTask;
        var itemBResponse = await itemBTask;

        foreach (var r in responses)
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest, badResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, itemBResponse.StatusCode);

        // Verify strictly sequential version numbers 1..7 on itemA with unbroken state chain
        var versionsA = (await (await client.GetAsync($"/api/v1/inventory-owners/{owner.Id}/items/{itemA.Id}/versions"))
            .Content.ReadFromJsonAsync<List<MasterDataVersionDto>>())!;
        Assert.Equal(7, versionsA.Count);
        Assert.Equal(Enumerable.Range(1, 7), versionsA.Select(v => v.VersionNumber));
        Assert.DoesNotContain(versionsA, v => v.Reason == "Invalid negative shelf life");

        for (int idx = 1; idx < versionsA.Count; idx++)
        {
            using var prevDoc = JsonDocument.Parse(versionsA[idx - 1].NewStateJson!);
            using var currPrevDoc = JsonDocument.Parse(versionsA[idx].PreviousStateJson!);
            Assert.Equal(
                prevDoc.RootElement.GetProperty("Name").GetString(),
                currPrevDoc.RootElement.GetProperty("Name").GetString());
        }

        // Verify independent itemB also progressed cleanly to versions 1..2
        var versionsB = (await (await client.GetAsync($"/api/v1/inventory-owners/{owner.Id}/items/{itemB.Id}/versions"))
            .Content.ReadFromJsonAsync<List<MasterDataVersionDto>>())!;
        Assert.Equal([1, 2], versionsB.Select(v => v.VersionNumber));
    }
}

public class RoleNormalizationAndHierarchyTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public RoleNormalizationAndHierarchyTests(TestWebApplicationFactory factory)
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
    public async Task RoleNormalization_Differently_Cased_Administrator_Works_On_User_And_Audit_Endpoints_Without_Escalation()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var adminLower = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_low_{Guid.NewGuid():N}", DisplayName = "Lower Admin", IsPlatformAdmin = false };
        var adminUpperPlat = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_up_{Guid.NewGuid():N}", DisplayName = "Upper Plat Admin", IsPlatformAdmin = true };
        var memberA = new PlatformUser { Id = Guid.NewGuid(), Username = $"mbr_a_{Guid.NewGuid():N}", DisplayName = "Member A" };
        var viewerLower = new PlatformUser { Id = Guid.NewGuid(), Username = $"vwr_low_{Guid.NewGuid():N}", DisplayName = "Lower Viewer" };
        var opMixed = new PlatformUser { Id = Guid.NewGuid(), Username = $"op_mix_{Guid.NewGuid():N}", DisplayName = "Mixed Op" };

        var orgA = new Organization { Id = Guid.NewGuid(), Name = $"NormOrgA_{Guid.NewGuid():N}", IsActive = true };
        var orgB = new Organization { Id = Guid.NewGuid(), Name = $"NormOrgB_{Guid.NewGuid():N}", IsActive = true };

        db.PlatformUsers.AddRange(adminLower, adminUpperPlat, memberA, viewerLower, opMixed);
        db.Organizations.AddRange(orgA, orgB);
        // Simulate differently cased legacy/seeded roles in PostgreSQL
        db.OrganizationMemberships.AddRange(
            new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = adminLower.Id, Role = "administrator", IsActive = true },
            new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = memberA.Id, Role = "operator", IsActive = true },
            new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = viewerLower.Id, Role = "viewer", IsActive = true },
            new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = opMixed.Id, Role = "oPeRaToR", IsActive = true },
            new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgB.Id, UserId = adminUpperPlat.Id, Role = "ADMINISTRATOR", IsActive = true }
        );
        await db.SaveChangesAsync();

        var lowerClient = CreateUserClient(adminLower.Id);
        var upperPlatClient = CreateUserClient(adminUpperPlat.Id);
        var viewerClient = CreateUserClient(viewerLower.Id);
        var opClient = CreateUserClient(opMixed.Id);

        // Lowercase "administrator" works for GET /users, GET /users/{id}, GET /audit/identity
        var listLowerRes = await lowerClient.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.OK, listLowerRes.StatusCode);
        var visibleUsers = await listLowerRes.Content.ReadFromJsonAsync<List<PlatformUserDto>>();
        Assert.NotNull(visibleUsers);
        Assert.Contains(visibleUsers, u => u.Id == memberA.Id);

        Assert.Equal(HttpStatusCode.OK, (await lowerClient.GetAsync($"/api/v1/users/{memberA.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await lowerClient.GetAsync("/api/v1/audit/identity")).StatusCode);

        // Lowercase "administrator" without IsPlatformAdmin STILL cannot POST /users
        Assert.Equal(HttpStatusCode.Forbidden, (await lowerClient.PostAsJsonAsync("/api/v1/users",
            new CreatePlatformUserRequest($"deny_low_{Guid.NewGuid():N}", "Denied", null))).StatusCode);

        // Uppercase "ADMINISTRATOR" + IsPlatformAdmin works across POST /users, GET /users, GET /users/{id}, GET /audit/identity
        var createdRes = await upperPlatClient.PostAsJsonAsync("/api/v1/users",
            new CreatePlatformUserRequest($"up_created_{Guid.NewGuid():N}", "Upper Created", null));
        Assert.Equal(HttpStatusCode.Created, createdRes.StatusCode);
        var created = (await createdRes.Content.ReadFromJsonAsync<PlatformUserDto>())!;

        Assert.Equal(HttpStatusCode.OK, (await upperPlatClient.GetAsync("/api/v1/users")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await upperPlatClient.GetAsync($"/api/v1/users/{adminUpperPlat.Id}")).StatusCode);
        var auditRes = await upperPlatClient.GetAsync($"/api/v1/audit/identity?targetUserId={created.Id}");
        Assert.Equal(HttpStatusCode.OK, auditRes.StatusCode);
        var auditPage = (await auditRes.Content.ReadFromJsonAsync<PagedResult<PlatformIdentityAuditLogDto>>())!;
        Assert.Equal(1, auditPage.TotalCount);

        // Role canonicalization at write boundary (POST /memberships & POST /grants store canonical casing)
        var whRes = await lowerClient.PostAsJsonAsync($"/api/v1/organizations/{orgA.Id}/warehouses",
            new CreateWarehouseRequest($"WH-NRM-{Guid.NewGuid():N}"[..10], "Norm WH"));
        Assert.Equal(HttpStatusCode.Created, whRes.StatusCode);
        var wh = (await whRes.Content.ReadFromJsonAsync<WarehouseDto>())!;

        var newMbrUser = new PlatformUser { Id = Guid.NewGuid(), Username = $"nrm_u_{Guid.NewGuid():N}", DisplayName = "Norm User" };
        db.PlatformUsers.Add(newMbrUser);
        await db.SaveChangesAsync();

        var mbrWrite = await lowerClient.PostAsJsonAsync($"/api/v1/organizations/{orgA.Id}/memberships",
            new CreateMembershipRequest(newMbrUser.Id, "oPeRaToR"));
        Assert.Equal(HttpStatusCode.Created, mbrWrite.StatusCode);
        var mbrDto = (await mbrWrite.Content.ReadFromJsonAsync<OrganizationMembershipDto>())!;
        Assert.Equal("Operator", mbrDto.Role);

        var grantWrite = await lowerClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants",
            new CreateWarehouseAccessGrantRequest(newMbrUser.Id, "warehouseadmin", null));
        Assert.Equal(HttpStatusCode.Created, grantWrite.StatusCode);
        var grantDto = (await grantWrite.Content.ReadFromJsonAsync<WarehouseAccessGrantDto>())!;
        Assert.Equal("WarehouseAdmin", grantDto.GrantedRole);

        // Differently cased Viewer and Operator cannot access admin endpoints
        foreach (var nonAdminClient in new[] { viewerClient, opClient })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await nonAdminClient.PostAsJsonAsync("/api/v1/users",
                new CreatePlatformUserRequest($"esc_{Guid.NewGuid():N}", "Esc", null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await nonAdminClient.GetAsync("/api/v1/users")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await nonAdminClient.GetAsync($"/api/v1/users/{memberA.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await nonAdminClient.GetAsync("/api/v1/audit/identity")).StatusCode);
        }
    }
}

public class ExtendedRoleMatrixAndUomBoundaryTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public ExtendedRoleMatrixAndUomBoundaryTests(TestWebApplicationFactory factory)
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
    public async Task V01_Auditor_And_Viewer_Negative_Write_Matrix_And_Legitimate_Operator_Roles_Enforced()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"mx_adm_{Guid.NewGuid():N}", DisplayName = "Matrix Admin" };
        var auditor = new PlatformUser { Id = Guid.NewGuid(), Username = $"mx_aud_{Guid.NewGuid():N}", DisplayName = "Matrix Auditor" };
        var viewer = new PlatformUser { Id = Guid.NewGuid(), Username = $"mx_vwr_{Guid.NewGuid():N}", DisplayName = "Matrix Viewer" };
        var op = new PlatformUser { Id = Guid.NewGuid(), Username = $"mx_op_{Guid.NewGuid():N}", DisplayName = "Matrix Operator" };
        var invMgr = new PlatformUser { Id = Guid.NewGuid(), Username = $"mx_mgr_{Guid.NewGuid():N}", DisplayName = "Matrix InvMgr" };
        var whAdmin = new PlatformUser { Id = Guid.NewGuid(), Username = $"mx_wha_{Guid.NewGuid():N}", DisplayName = "Matrix WhAdmin" };
        db.PlatformUsers.AddRange(admin, auditor, viewer, op, invMgr, whAdmin);
        await db.SaveChangesAsync();

        var adminClient = CreateUserClient(admin.Id);
        var auditorClient = CreateUserClient(auditor.Id);
        var viewerClient = CreateUserClient(viewer.Id);
        var opClient = CreateUserClient(op.Id);
        var mgrClient = CreateUserClient(invMgr.Id);
        var whAdminClient = CreateUserClient(whAdmin.Id);

        var org = (await (await adminClient.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"MxOrg_{Guid.NewGuid():N}"))).Content.ReadFromJsonAsync<OrganizationDto>())!;
        await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships", new CreateMembershipRequest(auditor.Id, "Auditor"));
        await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships", new CreateMembershipRequest(viewer.Id, "Viewer"));
        await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships", new CreateMembershipRequest(op.Id, "Operator"));
        await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships", new CreateMembershipRequest(invMgr.Id, "InventoryManager"));
        await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships", new CreateMembershipRequest(whAdmin.Id, "WarehouseAdmin"));

        var wh = (await (await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/warehouses", new CreateWarehouseRequest($"WH-MX-{Guid.NewGuid():N}"[..10], "Matrix WH"))).Content.ReadFromJsonAsync<WarehouseDto>())!;
        await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants", new CreateWarehouseAccessGrantRequest(auditor.Id, "Auditor", null));
        await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants", new CreateWarehouseAccessGrantRequest(viewer.Id, "Viewer", null));
        await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants", new CreateWarehouseAccessGrantRequest(op.Id, "Operator", null));
        await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants", new CreateWarehouseAccessGrantRequest(whAdmin.Id, "WarehouseAdmin", null));

        var zone = (await (await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/zones", new CreateZoneRequest("Z-MX", "Zone MX", "Standard"))).Content.ReadFromJsonAsync<WarehouseZoneDto>())!;
        var bin = (await (await adminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/bins", new CreateBinRequest(zone.Id, "BIN-MX", null, null, null, null, "Standard", null, null))).Content.ReadFromJsonAsync<WarehouseBinDto>())!;
        var owner = (await (await adminClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/inventory-owners", new CreateInventoryOwnerRequest($"OMX-{Guid.NewGuid():N}"[..10], "Matrix Owner"))).Content.ReadFromJsonAsync<InventoryOwnerDto>())!;
        var item = (await (await adminClient.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items", new CreateItemRequest("MX-SKU", "Matrix Item", null, "EA", null, null, null, null))).Content.ReadFromJsonAsync<ItemDto>())!;
        var conv = (await (await adminClient.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions", new CreateItemUomConversionRequest("BOX", "EA", 10m))).Content.ReadFromJsonAsync<ItemUomConversionDto>())!;
        var ident = (await (await adminClient.PostAsJsonAsync($"/api/v1/items/{item.Id}/identifiers", new CreateItemIdentifierRequest("EAN13", "1112223334445", "EA"))).Content.ReadFromJsonAsync<ItemIdentifierDto>())!;

        // Auditor can read audit/history but is denied all mutations
        Assert.Equal(HttpStatusCode.OK, (await auditorClient.GetAsync($"/api/v1/audit/master-data?organizationId={org.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await auditorClient.GetAsync($"/api/v1/history/master-data?organizationId={org.Id}")).StatusCode);

        foreach (var roClient in new[] { auditorClient, viewerClient })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items", new CreateItemRequest("DENY-SKU", "Deny", null, "EA", null, null, null, null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PutAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items/{item.Id}", new UpdateItemRequest("Deny", null, null, null, null, null, null, null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions", new CreateItemUomConversionRequest("PAL", "EA", 100m))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PutAsJsonAsync($"/api/v1/items/{item.Id}/conversions/{conv.Id}", new UpdateItemUomConversionRequest(20m, true, null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PostAsJsonAsync($"/api/v1/items/{item.Id}/identifiers", new CreateItemIdentifierRequest("SKU_ALT", "DENY", null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.DeleteAsync($"/api/v1/items/{item.Id}/identifiers/{ident.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments", new AssignOwnerWarehouseRequest(wh.Id))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.DeleteAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments/{wh.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/zones", new CreateZoneRequest("Z-DENY", "Deny", "Standard"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/bins", new CreateBinRequest(zone.Id, "B-DENY", null, null, null, null, "Standard", null, null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PutAsJsonAsync($"/api/v1/warehouses/{wh.Id}/bins/{bin.Id}", new UpdateBinRequest(null, null, null, null, null, null, null, null, true, null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants", new CreateWarehouseAccessGrantRequest(op.Id, "Operator", null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.DeleteAsync($"/api/v1/warehouses/{wh.Id}/grants/{op.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/warehouses", new CreateWarehouseRequest("WH-D", "Deny"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/inventory-owners", new CreateInventoryOwnerRequest("OD", "Deny"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roClient.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/memberships", new CreateMembershipRequest(op.Id, "Operator"))).StatusCode);
        }

        // Legitimate Operator & InventoryManager can mutate items/conversions/identifiers
        var opItemRes = await opClient.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest("OP-SKU", "Operator Item", null, "EA", null, null, null, null));
        Assert.Equal(HttpStatusCode.Created, opItemRes.StatusCode);
        var opItem = (await opItemRes.Content.ReadFromJsonAsync<ItemDto>())!;

        Assert.Equal(HttpStatusCode.OK, (await mgrClient.PutAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items/{opItem.Id}",
            new UpdateItemRequest("Manager Updated", null, null, null, null, null, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await opClient.PostAsJsonAsync($"/api/v1/items/{opItem.Id}/conversions",
            new CreateItemUomConversionRequest("CASE", "EA", 24m))).StatusCode);

        // Operator cannot perform WarehouseAdmin bin writes or Admin grants
        Assert.Equal(HttpStatusCode.Forbidden, (await opClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/bins",
            new CreateBinRequest(zone.Id, "B-OP-DENY", null, null, null, null, "Standard", null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await opClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants",
            new CreateWarehouseAccessGrantRequest(invMgr.Id, "Operator", null))).StatusCode);

        // WarehouseAdmin can create/update bins in granted warehouse, cannot issue org-admin grants
        Assert.Equal(HttpStatusCode.Created, (await whAdminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/bins",
            new CreateBinRequest(zone.Id, "B-WHA-OK", null, null, null, null, "Standard", null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await whAdminClient.PostAsJsonAsync($"/api/v1/warehouses/{wh.Id}/grants",
            new CreateWarehouseAccessGrantRequest(invMgr.Id, "Operator", null))).StatusCode);
    }

    [Fact]
    public async Task Uom_TwoHop_And_Large_Numeric18Scale6_Precision_And_Overflow_Handled_Safely()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"uoml_{Guid.NewGuid():N}", DisplayName = "UOM Large Admin" };
        db.PlatformUsers.Add(admin);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var org = (await (await client.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest($"UomLargeOrg_{Guid.NewGuid():N}"))).Content.ReadFromJsonAsync<OrganizationDto>())!;
        var owner = (await (await client.PostAsJsonAsync($"/api/v1/organizations/{org.Id}/inventory-owners", new CreateInventoryOwnerRequest($"OUL-{Guid.NewGuid():N}"[..10], "UOM Large Owner"))).Content.ReadFromJsonAsync<InventoryOwnerDto>())!;
        var item = (await (await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest("UOM-LARGE-1", "Large Precision Item", null, "EA", null, null, null, null))).Content.ReadFromJsonAsync<ItemDto>())!;

        // Two-hop repeating conversion: 1 PACK = 3 EA, 1 BOX = 7 EA -> 1 PACK = 3/7 BOX
        await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions", new CreateItemUomConversionRequest("PACK", "EA", 3m));
        await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions", new CreateItemUomConversionRequest("BOX", "EA", 7m));

        var twoHopRes = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/convert", new ConvertQuantityRequest(1m, "PACK", "BOX"));
        Assert.Equal(HttpStatusCode.OK, twoHopRes.StatusCode);
        var twoHop = (await twoHopRes.Content.ReadFromJsonAsync<ConvertQuantityResponse>())!;
        Assert.Equal(0.428571m, twoHop.ConvertedQuantity);
        Assert.True(twoHop.WasRounded);
        Assert.False(twoHop.IsExact);
        Assert.Equal(0.000001m, twoHop.RemainderOrDifference);
        Assert.Equal("PACK", twoHop.RemainderUnit);

        // Large valid numeric(18,6) 2-hop conversion where decimal*decimal would lose low-order fractional digits:
        // 1 BIG = 999999999999.999999 EA, 1 EA = 0.000001 TINY -> 1 BIG = 999999.999999999999 TINY -> rounds to 1000000.000000 TINY
        await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions", new CreateItemUomConversionRequest("BIG", "EA", 999999999999.999999m));
        await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions", new CreateItemUomConversionRequest("EA", "TINY", 0.000001m));

        var largeRes = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/convert", new ConvertQuantityRequest(1m, "BIG", "TINY"));
        Assert.Equal(HttpStatusCode.OK, largeRes.StatusCode);
        var large = (await largeRes.Content.ReadFromJsonAsync<ConvertQuantityResponse>())!;
        Assert.Equal(1000000.000000m, large.ConvertedQuantity);
        Assert.True(large.WasRounded);
        Assert.False(large.IsExact);
        Assert.Equal(-0.000001m, large.RemainderOrDifference);
        Assert.Equal("EA", large.RemainderUnit);

        // Overflow beyond .NET decimal range returns controlled 400 Bad Request instead of 500 or silent corruption
        await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions", new CreateItemUomConversionRequest("EA", "MEGA", 999999999999.999999m));
        var overflowRes = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/convert",
            new ConvertQuantityRequest(999999999999.999999m, "BIG", "MEGA"));
        Assert.Equal(HttpStatusCode.BadRequest, overflowRes.StatusCode);
    }
}
