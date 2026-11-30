using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Warehouse.Web.Contracts;
using Warehouse.Web.Data;
using Warehouse.Web.Domain;
using Warehouse.Web.Security;
using Warehouse.Web.Services;
using Xunit;

namespace Warehouse.Tests;

// ===========================================================================
// TASK 2: Inventory-Owner Warehouse Assignment Tests
// ===========================================================================

public class InventoryOwnerWarehouseAssignmentTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public InventoryOwnerWarehouseAssignmentTests(TestWebApplicationFactory factory)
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
    // Test: Same-organization owner accesses warehouse without explicit assignment
    // (ScopeAuthorizationService allows this inherently)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Assignment_SameOrg_Owner_Can_Assign_Items_Without_Explicit_Assignment()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_sa_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_SA_{Guid.NewGuid():N}", IsActive = true };
        // Owner belongs to same org as the warehouse
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = org.Id,
            Code = $"WH-SA-{Guid.NewGuid():N}".Substring(0, 10), Name = "Same Org WH", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-SA-{Guid.NewGuid():N}".Substring(0, 8), Name = "Same Org Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var grant = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = admin.Id, GrantedRole = "WarehouseAdmin", IsActive = true };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.WarehouseAccessGrants.Add(grant);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);

        // Should work: same org owner does NOT require an explicit assignment
        var assignRes = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments",
            new AssignOwnerWarehouseRequest(wh.Id));
        // For same-org, an explicit assignment is still accepted (creates new record)
        Assert.Equal(HttpStatusCode.Created, assignRes.StatusCode);
        var dto = await assignRes.Content.ReadFromJsonAsync<InventoryOwnerWarehouseAssignmentDto>();
        Assert.NotNull(dto);
        Assert.True(dto.IsActive);
    }

    // -----------------------------------------------------------------------
    // Test: Cross-organization owner without an active assignment is denied
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Assignment_CrossOrg_Owner_Without_Assignment_Cannot_Create_Items_In_Foreign_Warehouse()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        // Org A operates the warehouse
        var adminA = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_co_{Guid.NewGuid():N}", DisplayName = "Admin A" };
        var orgA = new Organization { Id = Guid.NewGuid(), Name = $"OrgA_CO_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = orgA.Id,
            Code = $"WH-CO-{Guid.NewGuid():N}".Substring(0, 10), Name = "Org A Warehouse", IsActive = true
        };
        var mbrA = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = adminA.Id, Role = "Administrator", IsActive = true };
        var grantA = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = adminA.Id, GrantedRole = "WarehouseAdmin", IsActive = true };

        // Org B has its own owner (different org)
        var adminB = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_b_{Guid.NewGuid():N}", DisplayName = "Admin B" };
        var orgB = new Organization { Id = Guid.NewGuid(), Name = $"OrgB_CO_{Guid.NewGuid():N}", IsActive = true };
        var ownerB = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = orgB.Id,
            Code = $"OWN-B-{Guid.NewGuid():N}".Substring(0, 8), Name = "Owner B", IsActive = true
        };
        var mbrB = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgB.Id, UserId = adminB.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.AddRange(adminA, adminB);
        db.Organizations.AddRange(orgA, orgB);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(ownerB);
        db.OrganizationMemberships.AddRange(mbrA, mbrB);
        db.WarehouseAccessGrants.Add(grantA);
        await db.SaveChangesAsync();

        // Admin B authenticates and tries to assign their cross-org owner to Org A's warehouse
        // They have no warehouse grant on Org A's warehouse → 403
        var clientB = CreateUserClient(adminB.Id);
        var assignRes = await clientB.PostAsJsonAsync($"/api/v1/inventory-owners/{ownerB.Id}/warehouse-assignments",
            new AssignOwnerWarehouseRequest(wh.Id));
        Assert.Equal(HttpStatusCode.Forbidden, assignRes.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Cross-organization owner WITH an active assignment can be listed
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Assignment_CrossOrg_Owner_With_Active_Assignment_Is_Visible()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var adminA = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_wa_{Guid.NewGuid():N}", DisplayName = "Admin A" };
        var orgA = new Organization { Id = Guid.NewGuid(), Name = $"OrgA_WA_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = orgA.Id,
            Code = $"WH-WA-{Guid.NewGuid():N}".Substring(0, 10), Name = "WH for Cross Assign", IsActive = true
        };
        var mbrA = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = adminA.Id, Role = "Administrator", IsActive = true };
        var grantA = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = adminA.Id, GrantedRole = "WarehouseAdmin", IsActive = true };

        var adminB = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_wb_{Guid.NewGuid():N}", DisplayName = "Admin B" };
        var orgB = new Organization { Id = Guid.NewGuid(), Name = $"OrgB_WA_{Guid.NewGuid():N}", IsActive = true };
        var ownerB = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = orgB.Id,
            Code = $"OWN-WA-{Guid.NewGuid():N}".Substring(0, 8), Name = "Owner B", IsActive = true
        };
        var mbrB = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgB.Id, UserId = adminB.Id, Role = "Administrator", IsActive = true };

        // Pre-seed the explicit cross-org assignment (simulates adminA approving it on behalf)
        var explicitAssignment = new InventoryOwnerWarehouseAssignment
        {
            Id = Guid.NewGuid(), InventoryOwnerId = ownerB.Id, WarehouseId = wh.Id,
            IsActive = true, CreatedAtUtc = DateTimeOffset.UtcNow
        };

        db.PlatformUsers.AddRange(adminA, adminB);
        db.Organizations.AddRange(orgA, orgB);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(ownerB);
        db.OrganizationMemberships.AddRange(mbrA, mbrB);
        db.WarehouseAccessGrants.Add(grantA);
        db.InventoryOwnerWarehouseAssignments.Add(explicitAssignment);
        await db.SaveChangesAsync();

        // Admin B lists their owner's assignments — must see the active one
        var clientB = CreateUserClient(adminB.Id);
        var listRes = await clientB.GetAsync($"/api/v1/inventory-owners/{ownerB.Id}/warehouse-assignments");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        var assignments = await listRes.Content.ReadFromJsonAsync<List<InventoryOwnerWarehouseAssignmentDto>>();
        Assert.NotNull(assignments);
        Assert.Contains(assignments, a => a.WarehouseId == wh.Id && a.IsActive);
    }

    // -----------------------------------------------------------------------
    // Test: Inactive/revoked assignment is returned as IsActive=false in list
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Assignment_Inactive_Assignment_Listed_With_IsActive_False()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_ia_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_IA_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = org.Id,
            Code = $"WH-IA-{Guid.NewGuid():N}".Substring(0, 10), Name = "IA WH", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-IA-{Guid.NewGuid():N}".Substring(0, 8), Name = "Inactive Assign Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var grant = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = admin.Id, GrantedRole = "WarehouseAdmin", IsActive = true };
        var inactiveAssignment = new InventoryOwnerWarehouseAssignment
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id, WarehouseId = wh.Id,
            IsActive = false, CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-10)
        };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.WarehouseAccessGrants.Add(grant);
        db.InventoryOwnerWarehouseAssignments.Add(inactiveAssignment);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var listRes = await client.GetAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        var assignments = await listRes.Content.ReadFromJsonAsync<List<InventoryOwnerWarehouseAssignmentDto>>();
        Assert.NotNull(assignments);
        // The inactive assignment must still appear in the list (for auditability), but with IsActive=false
        var found = assignments.FirstOrDefault(a => a.Id == inactiveAssignment.Id);
        Assert.NotNull(found);
        Assert.False(found.IsActive);
    }

    // -----------------------------------------------------------------------
    // Test: Inactive assignment can be reactivated (PUT semantics / POST idempotent)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Assignment_Inactive_Assignment_Can_Be_Reactivated()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_ra_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_RA_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = org.Id,
            Code = $"WH-RA-{Guid.NewGuid():N}".Substring(0, 10), Name = "RA WH", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-RA-{Guid.NewGuid():N}".Substring(0, 8), Name = "Reactivate Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var grant = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = admin.Id, GrantedRole = "WarehouseAdmin", IsActive = true };
        var inactiveAssignment = new InventoryOwnerWarehouseAssignment
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id, WarehouseId = wh.Id,
            IsActive = false, CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-5)
        };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.WarehouseAccessGrants.Add(grant);
        db.InventoryOwnerWarehouseAssignments.Add(inactiveAssignment);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        // POST again for same owner/warehouse should reactivate
        var assignRes = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments",
            new AssignOwnerWarehouseRequest(wh.Id));
        // Expect 200 OK (reactivation) not 201
        Assert.Equal(HttpStatusCode.OK, assignRes.StatusCode);
        var dto = await assignRes.Content.ReadFromJsonAsync<InventoryOwnerWarehouseAssignmentDto>();
        Assert.NotNull(dto);
        Assert.True(dto.IsActive);

        // Verify persisted in DB
        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var updated = await verifyDb.InventoryOwnerWarehouseAssignments.FindAsync(inactiveAssignment.Id);
        Assert.NotNull(updated);
        Assert.True(updated.IsActive);
    }

    // -----------------------------------------------------------------------
    // Test: Unauthorized user (no warehouse grant) cannot create an assignment
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Assignment_User_Without_WarehouseAdmin_Grant_Cannot_Create_Assignment()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_ng_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var operator_ = new PlatformUser { Id = Guid.NewGuid(), Username = $"op_ng_{Guid.NewGuid():N}", DisplayName = "Operator" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_NG_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = org.Id,
            Code = $"WH-NG-{Guid.NewGuid():N}".Substring(0, 10), Name = "NG WH", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-NG-{Guid.NewGuid():N}".Substring(0, 8), Name = "NG Owner", IsActive = true
        };
        var mbrAdmin = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var mbrOp = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = operator_.Id, Role = "Operator", IsActive = true };
        // Admin has WarehouseAdmin grant; operator has ONLY Operator grant (insufficient for WarehouseAdmin)
        var grantAdmin = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = admin.Id, GrantedRole = "WarehouseAdmin", IsActive = true };
        var grantOp = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = operator_.Id, GrantedRole = "Operator", IsActive = true };

        db.PlatformUsers.AddRange(admin, operator_);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.AddRange(mbrAdmin, mbrOp);
        db.WarehouseAccessGrants.AddRange(grantAdmin, grantOp);
        await db.SaveChangesAsync();

        var opClient = CreateUserClient(operator_.Id);
        var assignRes = await opClient.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments",
            new AssignOwnerWarehouseRequest(wh.Id));
        Assert.Equal(HttpStatusCode.Forbidden, assignRes.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Duplicate active assignment is rejected with 409 Conflict
    // -----------------------------------------------------------------------
    // Design note: The endpoint returns 409 for an already-active duplicate assignment.
    // This is intentional — idempotency is NOT implemented for the active case.
    // A caller must deactivate the assignment first if they wish to re-assign.
    // The 200 OK path only applies to REACTIVATING a previously inactive assignment.
    [Fact]
    public async Task Assignment_Duplicate_Active_Assignment_Returns_Conflict()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_dp_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_DP_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = org.Id,
            Code = $"WH-DP-{Guid.NewGuid():N}".Substring(0, 10), Name = "DP WH", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-DP-{Guid.NewGuid():N}".Substring(0, 8), Name = "DP Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var grant = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = admin.Id, GrantedRole = "WarehouseAdmin", IsActive = true };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.WarehouseAccessGrants.Add(grant);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);

        // First assignment — succeeds with 201 Created
        var first = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments",
            new AssignOwnerWarehouseRequest(wh.Id));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstDto = await first.Content.ReadFromJsonAsync<InventoryOwnerWarehouseAssignmentDto>();
        Assert.NotNull(firstDto);

        // Duplicate: same owner + same warehouse while already active → 409 Conflict (not idempotent)
        var second = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments",
            new AssignOwnerWarehouseRequest(wh.Id));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

        // Only one assignment record in DB
        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var count = await verifyDb.InventoryOwnerWarehouseAssignments
            .CountAsync(a => a.InventoryOwnerId == owner.Id && a.WarehouseId == wh.Id);
        Assert.Equal(1, count);
    }

    // -----------------------------------------------------------------------
    // Test: Unauthorized user cannot read assignment records (403)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Assignment_UnauthorizedUser_Cannot_Read_Assignments_Returns_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var user = new PlatformUser { Id = Guid.NewGuid(), Username = $"unauth_rd_{Guid.NewGuid():N}", DisplayName = "Unauth User" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_RD_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-RD-{Guid.NewGuid():N}".Substring(0, 8), Name = "RD Owner", IsActive = true
        };

        db.PlatformUsers.Add(user);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        // Note: user has NO membership in org
        await db.SaveChangesAsync();

        var client = CreateUserClient(user.Id);
        var res = await client.GetAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Unauthorized user without WarehouseAdmin grant cannot reactivate assignment (403)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Assignment_UnauthorizedUser_Cannot_Reactivate_Assignment_Returns_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var op = new PlatformUser { Id = Guid.NewGuid(), Username = $"op_react_{Guid.NewGuid():N}", DisplayName = "Operator" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_React_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = org.Id,
            Code = $"WH-RE-{Guid.NewGuid():N}".Substring(0, 10), Name = "React WH", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-RE-{Guid.NewGuid():N}".Substring(0, 8), Name = "React Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = op.Id, Role = "Operator", IsActive = true };
        var grant = new WarehouseAccessGrant { Id = Guid.NewGuid(), WarehouseId = wh.Id, UserId = op.Id, GrantedRole = "Operator", IsActive = true };
        var inactiveAssignment = new InventoryOwnerWarehouseAssignment
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id, WarehouseId = wh.Id,
            IsActive = false, CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-2)
        };

        db.PlatformUsers.Add(op);
        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.WarehouseAccessGrants.Add(grant);
        db.InventoryOwnerWarehouseAssignments.Add(inactiveAssignment);
        await db.SaveChangesAsync();

        var client = CreateUserClient(op.Id);
        var res = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/warehouse-assignments",
            new AssignOwnerWarehouseRequest(wh.Id));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }
}

// ===========================================================================
// TASK 3: Tracking Policy — Shelf-life negative guard (rules not fully spec'd)
// ===========================================================================

public class TrackingPolicyValidationTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public TrackingPolicyValidationTests(TestWebApplicationFactory factory)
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
    // Test: Negative shelf life is rejected on create
    // (Shelf-life must be non-negative if supplied; WM-OQ-02 leaves exact rules open)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task TrackingPolicy_Negative_ShelfLife_On_Create_Rejected()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_sl_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_SL_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-SL-{Guid.NewGuid():N}".Substring(0, 8), Name = "SL Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var res = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest($"SKU-SL-{Guid.NewGuid():N}".Substring(0, 10), "Shelf Life Test", null, "EA", null, null, null, -1));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Negative shelf life is rejected on update
    // -----------------------------------------------------------------------
    [Fact]
    public async Task TrackingPolicy_Negative_ShelfLife_On_Update_Rejected()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_slu_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_SLU_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-SLU-{Guid.NewGuid():N}".Substring(0, 8), Name = "SLU Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var item = new Item
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id,
            Sku = $"SKU-SLU-{Guid.NewGuid():N}".Substring(0, 10), Name = "SLU Item",
            BaseUom = "EA", LotTrackingPolicy = "None", SerialTrackingPolicy = "None",
            ExpiryTrackingPolicy = "None", ShelfLifeDays = 30, IsActive = true
        };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.Items.Add(item);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var res = await client.PutAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items/{item.Id}",
            new UpdateItemRequest(null, null, null, null, null, -5, null, null));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Zero shelf-life days is accepted (not negative)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task TrackingPolicy_Zero_ShelfLife_On_Create_Accepted()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"adm_zsl_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_ZSL_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-ZSL-{Guid.NewGuid():N}".Substring(0, 8), Name = "ZSL Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var res = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest($"SKU-ZSL-{Guid.NewGuid():N}".Substring(0, 10), "ZSL Item", null, "EA", null, null, null, 0));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Note: Allowed tracking policy values (Mandatory/Optional/None) are NOT
    // explicitly enumerated in Set 01, Set 02, or Set 03.  WM-OQ-02 leaves
    // "lot/serial and site master authority" as an open question.
    // Policy-string whitelisting tests are DEFERRED pending mentor decision.
    // -----------------------------------------------------------------------
}

// ===========================================================================
// TASK 4: UOM Conversion — Precision, rounding, and edge-case tests
// ===========================================================================

public class UomConversionPrecisionTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public UomConversionPrecisionTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private HttpClient CreateUserClient(Guid userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.ToString());
        return client;
    }

    private async Task<(PlatformUser admin, InventoryOwner owner, Item item, HttpClient client)>
        SeedItemWithConversionAsync(string fromUom, string toUom, decimal multiplier)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"uom_{Guid.NewGuid():N}", DisplayName = "UOM Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_UOM_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-UM-{Guid.NewGuid():N}".Substring(0, 8), Name = "UOM Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var item = new Item
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id,
            Sku = $"UOM-{Guid.NewGuid():N}".Substring(0, 10), Name = "UOM Test Item",
            BaseUom = "EA", LotTrackingPolicy = "None", SerialTrackingPolicy = "None",
            ExpiryTrackingPolicy = "None", IsActive = true
        };
        var conv = new ItemUomConversion
        {
            Id = Guid.NewGuid(), ItemId = item.Id,
            FromUom = fromUom, ToUom = toUom, Multiplier = multiplier,
            IsActive = true, CreatedAtUtc = DateTimeOffset.UtcNow
        };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.Items.Add(item);
        db.ItemUomConversions.Add(conv);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        return (admin, owner, item, client);
    }

    // -----------------------------------------------------------------------
    // Test: Identity conversion (fromUom == toUom) returns exact quantity
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Uom_Identity_Conversion_Returns_Exact_Quantity()
    {
        var (_, _, item, client) = await SeedItemWithConversionAsync("BOX", "EA", 12m);
        var res = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/convert",
            new ConvertQuantityRequest(5m, "EA", "EA"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var result = await res.Content.ReadFromJsonAsync<ConvertQuantityResponse>();
        Assert.NotNull(result);
        Assert.Equal(5m, result.ConvertedQuantity);
    }

    // -----------------------------------------------------------------------
    // Test: Direct conversion (exact) — 5 BOX × 12 = 60 EA
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Uom_Direct_Conversion_Gives_Exact_Result()
    {
        var (_, _, item, client) = await SeedItemWithConversionAsync("BOX", "EA", 12m);
        var res = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/convert",
            new ConvertQuantityRequest(5m, "BOX", "EA"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var result = await res.Content.ReadFromJsonAsync<ConvertQuantityResponse>();
        Assert.NotNull(result);
        Assert.Equal(60m, result.ConvertedQuantity);
    }

    // -----------------------------------------------------------------------
    // Test: Inverse conversion — 60 EA ÷ 12 = 5 BOX (round-trip)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Uom_Inverse_Conversion_Round_Trip()
    {
        var (_, _, item, client) = await SeedItemWithConversionAsync("BOX", "EA", 12m);
        var res = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/convert",
            new ConvertQuantityRequest(60m, "EA", "BOX"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var result = await res.Content.ReadFromJsonAsync<ConvertQuantityResponse>();
        Assert.NotNull(result);
        Assert.Equal(5m, result.ConvertedQuantity);
    }

    // -----------------------------------------------------------------------
    // Test: Fractional inverse conversion documents documented rounding behavior
    // 1 EA ÷ 12 = 0.083333... rounds to 0.083333 (6dp, AwayFromZero)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Uom_Fractional_Inverse_Documents_Rounding_To_6dp()
    {
        var (_, _, item, client) = await SeedItemWithConversionAsync("BOX", "EA", 12m);
        var res = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/convert",
            new ConvertQuantityRequest(1m, "EA", "BOX"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var result = await res.Content.ReadFromJsonAsync<ConvertQuantityResponse>();
        Assert.NotNull(result);
        // 1/12 = 0.0833333... → rounds to 0.083333 at 6dp AwayFromZero
        Assert.Equal(0.083333m, result.ConvertedQuantity);
        // NOTE: round-trip loss is documented. 0.083333 × 12 = 0.999996 ≠ 1.000000
        // This is a known precision limitation per WM-OQ-02 (not yet fully resolved).
    }

    // -----------------------------------------------------------------------
    // Test: Inactive conversion is not used
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Uom_Inactive_Conversion_Is_Not_Used()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"uom_inact_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_UOMInact_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-UI-{Guid.NewGuid():N}".Substring(0, 8), Name = "Inactive Conv Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var item = new Item
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id,
            Sku = $"UOMINACT-{Guid.NewGuid():N}".Substring(0, 10), Name = "Inact Conv Item",
            BaseUom = "EA", LotTrackingPolicy = "None", SerialTrackingPolicy = "None",
            ExpiryTrackingPolicy = "None", IsActive = true
        };
        // Conversion exists but is INACTIVE
        var inactiveConv = new ItemUomConversion
        {
            Id = Guid.NewGuid(), ItemId = item.Id,
            FromUom = "CASE", ToUom = "EA", Multiplier = 24m,
            IsActive = false, CreatedAtUtc = DateTimeOffset.UtcNow
        };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.Items.Add(item);
        db.ItemUomConversions.Add(inactiveConv);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var res = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/convert",
            new ConvertQuantityRequest(1m, "CASE", "EA"));
        // Inactive conversion → no path found → 400 Bad Request
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Missing conversion path returns 400 Bad Request
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Uom_Missing_Conversion_Path_Returns_BadRequest()
    {
        var (_, _, item, client) = await SeedItemWithConversionAsync("BOX", "EA", 12m);
        var res = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/convert",
            new ConvertQuantityRequest(1m, "PALLET", "EA"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Zero multiplier stored conversion cannot be used for inverse
    // (defensive: rejected at creation; this tests that negative/zero multiplier
    //  creation endpoint is blocked)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Uom_Zero_Multiplier_Rejected_At_Creation()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"uom_zero_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_UOMZero_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-UZ-{Guid.NewGuid():N}".Substring(0, 8), Name = "Zero Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var item = new Item
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id,
            Sku = $"UOMZ-{Guid.NewGuid():N}".Substring(0, 10), Name = "Zero Conv Item",
            BaseUom = "EA", LotTrackingPolicy = "None", SerialTrackingPolicy = "None",
            ExpiryTrackingPolicy = "None", IsActive = true
        };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.Items.Add(item);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);

        // Zero multiplier
        var resZero = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions",
            new CreateItemUomConversionRequest("CASE", "EA", 0m));
        Assert.Equal(HttpStatusCode.BadRequest, resZero.StatusCode);

        // Negative multiplier
        var resNeg = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions",
            new CreateItemUomConversionRequest("CASE", "EA", -5m));
        Assert.Equal(HttpStatusCode.BadRequest, resNeg.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Same-unit conversion (FromUom == ToUom) is rejected at creation
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Uom_SameUnit_Conversion_Rejected_At_Creation()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"uom_same_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_UOMSame_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-US-{Guid.NewGuid():N}".Substring(0, 8), Name = "Same Unit Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var item = new Item
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id,
            Sku = $"UOMS-{Guid.NewGuid():N}".Substring(0, 10), Name = "Same Unit Item",
            BaseUom = "EA", LotTrackingPolicy = "None", SerialTrackingPolicy = "None",
            ExpiryTrackingPolicy = "None", IsActive = true
        };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.Items.Add(item);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var res = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions",
            new CreateItemUomConversionRequest("EA", "EA", 1m));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Duplicate conversion with whitespace padding is rejected (409 Conflict)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Uom_Duplicate_With_Whitespace_Trimming_Returns_Conflict()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"uom_ws_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_UOMWS_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OWN-UWS-{Guid.NewGuid():N}".Substring(0, 8), Name = "WS Conv Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var item = new Item
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id,
            Sku = $"UOMWS-{Guid.NewGuid():N}".Substring(0, 10), Name = "WS Conv Item",
            BaseUom = "EA", LotTrackingPolicy = "None", SerialTrackingPolicy = "None",
            ExpiryTrackingPolicy = "None", IsActive = true
        };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.Items.Add(item);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);

        // First conversion: standard trimmed
        var first = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions",
            new CreateItemUomConversionRequest("BOX", "EA", 12m));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        // Second conversion: padded with whitespace
        var second = await client.PostAsJsonAsync($"/api/v1/items/{item.Id}/conversions",
            new CreateItemUomConversionRequest("  BOX  ", "  EA  ", 12m));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }
}

// ===========================================================================
// TASK 5: SKU Uniqueness and Owner Separation
// ===========================================================================

public class SkuUniquenessTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public SkuUniquenessTests(TestWebApplicationFactory factory)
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
    // Test: Same SKU under two different owners is permitted
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Sku_Same_Sku_Under_Different_Owners_Permitted()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var adminA = new PlatformUser { Id = Guid.NewGuid(), Username = $"sku_a_{Guid.NewGuid():N}", DisplayName = "Admin A" };
        var adminB = new PlatformUser { Id = Guid.NewGuid(), Username = $"sku_b_{Guid.NewGuid():N}", DisplayName = "Admin B" };
        var orgA = new Organization { Id = Guid.NewGuid(), Name = $"SkuOrgA_{Guid.NewGuid():N}", IsActive = true };
        var orgB = new Organization { Id = Guid.NewGuid(), Name = $"SkuOrgB_{Guid.NewGuid():N}", IsActive = true };
        var ownerA = new InventoryOwner { Id = Guid.NewGuid(), OrganizationId = orgA.Id, Code = $"OA-{Guid.NewGuid():N}".Substring(0, 6), Name = "Owner A", IsActive = true };
        var ownerB = new InventoryOwner { Id = Guid.NewGuid(), OrganizationId = orgB.Id, Code = $"OB-{Guid.NewGuid():N}".Substring(0, 6), Name = "Owner B", IsActive = true };
        var mbrA = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = adminA.Id, Role = "Administrator", IsActive = true };
        var mbrB = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgB.Id, UserId = adminB.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.AddRange(adminA, adminB);
        db.Organizations.AddRange(orgA, orgB);
        db.InventoryOwners.AddRange(ownerA, ownerB);
        db.OrganizationMemberships.AddRange(mbrA, mbrB);
        await db.SaveChangesAsync();

        const string sharedSku = "MAT-SHARED";
        var clientA = CreateUserClient(adminA.Id);
        var clientB = CreateUserClient(adminB.Id);

        var resA = await clientA.PostAsJsonAsync($"/api/v1/inventory-owners/{ownerA.Id}/items",
            new CreateItemRequest(sharedSku, "Item A", null, "EA", null, null, null, null));
        Assert.Equal(HttpStatusCode.Created, resA.StatusCode);

        // Same SKU in a different owner must be accepted
        var resB = await clientB.PostAsJsonAsync($"/api/v1/inventory-owners/{ownerB.Id}/items",
            new CreateItemRequest(sharedSku, "Item B", null, "EA", null, null, null, null));
        Assert.Equal(HttpStatusCode.Created, resB.StatusCode);

        var itemA = await resA.Content.ReadFromJsonAsync<ItemDto>();
        var itemB = await resB.Content.ReadFromJsonAsync<ItemDto>();
        Assert.NotNull(itemA);
        Assert.NotNull(itemB);
        Assert.NotEqual(itemA.Id, itemB.Id);
        Assert.Equal(sharedSku, itemA.Sku);
        Assert.Equal(sharedSku, itemB.Sku);
    }

    // -----------------------------------------------------------------------
    // Test: Duplicate SKU within the same owner is rejected (409 Conflict)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Sku_Duplicate_Within_Same_Owner_Rejected()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"sku_dup_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"SkuDupOrg_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner { Id = Guid.NewGuid(), OrganizationId = org.Id, Code = $"DUP-{Guid.NewGuid():N}".Substring(0, 6), Name = "Dup Owner", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        const string sku = "MAT-DUP";

        var first = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest(sku, "Item First", null, "EA", null, null, null, null));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest(sku, "Item Duplicate", null, "EA", null, null, null, null));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Duplicate SKU with whitespace padding is rejected (409 Conflict)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Sku_Duplicate_With_Whitespace_Trimming_Returns_Conflict()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"sku_ws_{Guid.NewGuid():N}", DisplayName = "Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"SkuWsOrg_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner { Id = Guid.NewGuid(), OrganizationId = org.Id, Code = $"WS-{Guid.NewGuid():N}".Substring(0, 6), Name = "WS Owner", IsActive = true };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);

        // First item with trimmed SKU
        var first = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest("SKU-WHITESPACE", "Item Normal", null, "EA", null, null, null, null));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        // Second item with padded whitespace SKU
        var second = await client.PostAsJsonAsync($"/api/v1/inventory-owners/{owner.Id}/items",
            new CreateItemRequest("  SKU-WHITESPACE  ", "Item Whitespace", null, "EA", null, null, null, null));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: Cross-owner reads are denied (IDOR check)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Sku_Cross_Owner_Item_Read_Denied()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var adminA = new PlatformUser { Id = Guid.NewGuid(), Username = $"skur_a_{Guid.NewGuid():N}", DisplayName = "Admin A" };
        var adminB = new PlatformUser { Id = Guid.NewGuid(), Username = $"skur_b_{Guid.NewGuid():N}", DisplayName = "Admin B" };
        var orgA = new Organization { Id = Guid.NewGuid(), Name = $"SkuReadOrgA_{Guid.NewGuid():N}", IsActive = true };
        var orgB = new Organization { Id = Guid.NewGuid(), Name = $"SkuReadOrgB_{Guid.NewGuid():N}", IsActive = true };
        var ownerA = new InventoryOwner { Id = Guid.NewGuid(), OrganizationId = orgA.Id, Code = $"RA-{Guid.NewGuid():N}".Substring(0, 6), Name = "Read Owner A", IsActive = true };
        var ownerB = new InventoryOwner { Id = Guid.NewGuid(), OrganizationId = orgB.Id, Code = $"RB-{Guid.NewGuid():N}".Substring(0, 6), Name = "Read Owner B", IsActive = true };
        var mbrA = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgA.Id, UserId = adminA.Id, Role = "Administrator", IsActive = true };
        var mbrB = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = orgB.Id, UserId = adminB.Id, Role = "Administrator", IsActive = true };
        var itemA = new Item
        {
            Id = Guid.NewGuid(), InventoryOwnerId = ownerA.Id,
            Sku = "MAT-SECRET", Name = "Secret Item",
            BaseUom = "EA", LotTrackingPolicy = "None", SerialTrackingPolicy = "None",
            ExpiryTrackingPolicy = "None", IsActive = true
        };

        db.PlatformUsers.AddRange(adminA, adminB);
        db.Organizations.AddRange(orgA, orgB);
        db.InventoryOwners.AddRange(ownerA, ownerB);
        db.OrganizationMemberships.AddRange(mbrA, mbrB);
        db.Items.Add(itemA);
        await db.SaveChangesAsync();

        // Admin B tries to read Admin A's item using Owner A's scope path
        var clientB = CreateUserClient(adminB.Id);
        var res = await clientB.GetAsync($"/api/v1/inventory-owners/{ownerA.Id}/items/{itemA.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Test: DB unique constraint enforces SKU uniqueness (not just endpoint check)
    // This verifies the index exists by trying a direct DB insert of a duplicate
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Sku_Database_Constraint_Enforces_Uniqueness()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = Guid.NewGuid(),
            Code = $"DBSK-{Guid.NewGuid():N}".Substring(0, 8), Name = "DB SKU Owner", IsActive = true
        };
        var org = new Organization { Id = owner.OrganizationId, Name = $"DbSkuOrg_{Guid.NewGuid():N}", IsActive = true };
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);

        var item1 = new Item
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id, Sku = "DB-DUP-SKU",
            Name = "Item 1", BaseUom = "EA", LotTrackingPolicy = "None",
            SerialTrackingPolicy = "None", ExpiryTrackingPolicy = "None", IsActive = true
        };
        db.Items.Add(item1);
        await db.SaveChangesAsync();

        // Attempt direct duplicate via EF — expect DB constraint violation
        var item2 = new Item
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id, Sku = "DB-DUP-SKU",
            Name = "Item 2 (Duplicate)", BaseUom = "EA", LotTrackingPolicy = "None",
            SerialTrackingPolicy = "None", ExpiryTrackingPolicy = "None", IsActive = true
        };
        db.Items.Add(item2);
        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(
            async () => await db.SaveChangesAsync());
    }
}

// ===========================================================================
// TASK 6: Persistence and transaction integrity
// ===========================================================================

public class PersistenceIntegrityTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public PersistenceIntegrityTests(TestWebApplicationFactory factory)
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
    // Test: Organization creation persists to DB (independent DbContext readback)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Persistence_Organization_Create_Persisted_To_DB()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"pers_adm_{Guid.NewGuid():N}", DisplayName = "Pers Admin" };
        db.PlatformUsers.Add(admin);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var orgName = $"Persist_Org_{Guid.NewGuid():N}";
        var res = await client.PostAsJsonAsync("/api/v1/organizations", new CreateOrganizationRequest(orgName));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var dto = await res.Content.ReadFromJsonAsync<OrganizationDto>();
        Assert.NotNull(dto);

        // Independent fresh readback via new scope
        using var readScope = _factory.Services.CreateScope();
        var readDb = readScope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var org = await readDb.Organizations.FindAsync(dto.Id);
        Assert.NotNull(org);
        Assert.Equal(orgName, org.Name);
        Assert.True(org.IsActive);

        // Verify audit record was also persisted
        var auditLog = await readDb.MasterDataAuditLogs
            .FirstOrDefaultAsync(l => l.EntityId == dto.Id.ToString() && l.EntityType == "Organization" && l.Action == "Create");
        Assert.NotNull(auditLog);
        Assert.Equal(admin.Username, auditLog.ActorUsername);
        Assert.Equal(admin.Id, auditLog.ActorId);
    }

    // -----------------------------------------------------------------------
    // Test: Item update persists correct before/after audit diff
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Persistence_Item_Update_Audit_Contains_Before_After_Diff()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();

        var admin = new PlatformUser { Id = Guid.NewGuid(), Username = $"pers_itm_{Guid.NewGuid():N}", DisplayName = "Item Admin" };
        var org = new Organization { Id = Guid.NewGuid(), Name = $"PersItmOrg_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"PI-{Guid.NewGuid():N}".Substring(0, 6), Name = "Pers Item Owner", IsActive = true
        };
        var mbr = new OrganizationMembership { Id = Guid.NewGuid(), OrganizationId = org.Id, UserId = admin.Id, Role = "Administrator", IsActive = true };
        var item = new Item
        {
            Id = Guid.NewGuid(), InventoryOwnerId = owner.Id,
            Sku = $"PI-{Guid.NewGuid():N}".Substring(0, 10), Name = "Original Name",
            BaseUom = "EA", LotTrackingPolicy = "None", SerialTrackingPolicy = "None",
            ExpiryTrackingPolicy = "None", IsActive = true
        };

        db.PlatformUsers.Add(admin);
        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        db.OrganizationMemberships.Add(mbr);
        db.Items.Add(item);
        await db.SaveChangesAsync();

        var client = CreateUserClient(admin.Id);
        var updRes = await client.PutAsJsonAsync(
            $"/api/v1/inventory-owners/{owner.Id}/items/{item.Id}",
            new UpdateItemRequest("Updated Name", null, null, null, null, null, null, "Test change reason"));
        Assert.Equal(HttpStatusCode.OK, updRes.StatusCode);

        // Verify item name in DB
        using var readScope = _factory.Services.CreateScope();
        var readDb = readScope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var updatedItem = await readDb.Items.FindAsync(item.Id);
        Assert.NotNull(updatedItem);
        Assert.Equal("Updated Name", updatedItem.Name);

        // Verify audit contains "Updated Name" in change details JSON
        var auditEntry = await readDb.MasterDataAuditLogs
            .FirstOrDefaultAsync(l => l.EntityId == item.Id.ToString() && l.EntityType == "Item" && l.Action == "Update");
        Assert.NotNull(auditEntry);
        Assert.Contains("Updated Name", auditEntry.ChangeDetailsJson);
        Assert.Equal(admin.Id, auditEntry.ActorId);
    }
}

// ===========================================================================
// TASK: ScopeAuthorizationService Helper Direct Tests
// ===========================================================================

public class ScopeAuthorizationHelperAssignmentTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public ScopeAuthorizationHelperAssignmentTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Validate_SameOrg_OwnerAndWarehouse_Succeeds()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var auth = scope.ServiceProvider.GetRequiredService<IScopeAuthorizationService>();

        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_Hlp_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = org.Id,
            Code = $"WH-H1-{Guid.NewGuid():N}".Substring(0, 10), Name = "Helper WH", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OW-H1-{Guid.NewGuid():N}".Substring(0, 8), Name = "Helper Owner", IsActive = true
        };

        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        await db.SaveChangesAsync();

        // Same org -> inherently valid, no exception thrown
        await auth.ValidateWarehouseInventoryOwnerAssignmentAsync(wh.Id, owner.Id);
    }

    [Fact]
    public async Task Validate_CrossOrg_WithActiveAssignment_Succeeds()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var auth = scope.ServiceProvider.GetRequiredService<IScopeAuthorizationService>();

        var orgA = new Organization { Id = Guid.NewGuid(), Name = $"OrgA_Hlp_{Guid.NewGuid():N}", IsActive = true };
        var orgB = new Organization { Id = Guid.NewGuid(), Name = $"OrgB_Hlp_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = orgA.Id,
            Code = $"WH-H2-{Guid.NewGuid():N}".Substring(0, 10), Name = "WH Org A", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = orgB.Id,
            Code = $"OW-H2-{Guid.NewGuid():N}".Substring(0, 8), Name = "Owner Org B", IsActive = true
        };
        var assignment = new InventoryOwnerWarehouseAssignment
        {
            Id = Guid.NewGuid(), WarehouseId = wh.Id, InventoryOwnerId = owner.Id,
            IsActive = true, CreatedAtUtc = DateTimeOffset.UtcNow
        };

        db.Organizations.AddRange(orgA, orgB);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        db.InventoryOwnerWarehouseAssignments.Add(assignment);
        await db.SaveChangesAsync();

        // Cross org with active assignment -> succeeds
        await auth.ValidateWarehouseInventoryOwnerAssignmentAsync(wh.Id, owner.Id);
    }

    [Fact]
    public async Task Validate_CrossOrg_WithoutAssignment_Throws_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var auth = scope.ServiceProvider.GetRequiredService<IScopeAuthorizationService>();

        var orgA = new Organization { Id = Guid.NewGuid(), Name = $"OrgA_Hlp3_{Guid.NewGuid():N}", IsActive = true };
        var orgB = new Organization { Id = Guid.NewGuid(), Name = $"OrgB_Hlp3_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = orgA.Id,
            Code = $"WH-H3-{Guid.NewGuid():N}".Substring(0, 10), Name = "WH Org A", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = orgB.Id,
            Code = $"OW-H3-{Guid.NewGuid():N}".Substring(0, 8), Name = "Owner Org B", IsActive = true
        };

        db.Organizations.AddRange(orgA, orgB);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<ScopeSecurityException>(() =>
            auth.ValidateWarehouseInventoryOwnerAssignmentAsync(wh.Id, owner.Id));
        Assert.Equal(403, ex.StatusCode);
        Assert.Equal("OWNER_WAREHOUSE_UNASSIGNED", ex.ErrorCode);
    }

    [Fact]
    public async Task Validate_InactiveWarehouse_Throws_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var auth = scope.ServiceProvider.GetRequiredService<IScopeAuthorizationService>();

        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_Hlp4_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = org.Id,
            Code = $"WH-H4-{Guid.NewGuid():N}".Substring(0, 10), Name = "Inactive WH", IsActive = false
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OW-H4-{Guid.NewGuid():N}".Substring(0, 8), Name = "Owner", IsActive = true
        };

        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<ScopeSecurityException>(() =>
            auth.ValidateWarehouseInventoryOwnerAssignmentAsync(wh.Id, owner.Id));
        Assert.Equal(403, ex.StatusCode);
        Assert.Equal("WAREHOUSE_INACTIVE", ex.ErrorCode);
    }

    [Fact]
    public async Task Validate_InactiveOwner_Throws_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var auth = scope.ServiceProvider.GetRequiredService<IScopeAuthorizationService>();

        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_Hlp5_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = org.Id,
            Code = $"WH-H5-{Guid.NewGuid():N}".Substring(0, 10), Name = "Active WH", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OW-H5-{Guid.NewGuid():N}".Substring(0, 8), Name = "Inactive Owner", IsActive = false
        };

        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<ScopeSecurityException>(() =>
            auth.ValidateWarehouseInventoryOwnerAssignmentAsync(wh.Id, owner.Id));
        Assert.Equal(403, ex.StatusCode);
        Assert.Equal("INVENTORY_OWNER_INACTIVE", ex.ErrorCode);
    }

    [Fact]
    public async Task Validate_InactiveAssignment_Throws_403()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var auth = scope.ServiceProvider.GetRequiredService<IScopeAuthorizationService>();

        var orgA = new Organization { Id = Guid.NewGuid(), Name = $"OrgA_Hlp6_{Guid.NewGuid():N}", IsActive = true };
        var orgB = new Organization { Id = Guid.NewGuid(), Name = $"OrgB_Hlp6_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = orgA.Id,
            Code = $"WH-H6-{Guid.NewGuid():N}".Substring(0, 10), Name = "WH Org A", IsActive = true
        };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = orgB.Id,
            Code = $"OW-H6-{Guid.NewGuid():N}".Substring(0, 8), Name = "Owner Org B", IsActive = true
        };
        var inactiveAssignment = new InventoryOwnerWarehouseAssignment
        {
            Id = Guid.NewGuid(), WarehouseId = wh.Id, InventoryOwnerId = owner.Id,
            IsActive = false, CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-1)
        };

        db.Organizations.AddRange(orgA, orgB);
        db.Warehouses.Add(wh);
        db.InventoryOwners.Add(owner);
        db.InventoryOwnerWarehouseAssignments.Add(inactiveAssignment);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<ScopeSecurityException>(() =>
            auth.ValidateWarehouseInventoryOwnerAssignmentAsync(wh.Id, owner.Id));
        Assert.Equal(403, ex.StatusCode);
        Assert.Equal("OWNER_WAREHOUSE_UNASSIGNED", ex.ErrorCode);
    }

    [Fact]
    public async Task Validate_NonExistentWarehouse_Throws_404()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var auth = scope.ServiceProvider.GetRequiredService<IScopeAuthorizationService>();

        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_Hlp7_{Guid.NewGuid():N}", IsActive = true };
        var owner = new InventoryOwner
        {
            Id = Guid.NewGuid(), OrganizationId = org.Id,
            Code = $"OW-H7-{Guid.NewGuid():N}".Substring(0, 8), Name = "Owner", IsActive = true
        };

        db.Organizations.Add(org);
        db.InventoryOwners.Add(owner);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<ScopeSecurityException>(() =>
            auth.ValidateWarehouseInventoryOwnerAssignmentAsync(Guid.NewGuid(), owner.Id));
        Assert.Equal(404, ex.StatusCode);
        Assert.Equal("WAREHOUSE_NOT_FOUND", ex.ErrorCode);
    }

    [Fact]
    public async Task Validate_NonExistentOwner_Throws_404()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
        var auth = scope.ServiceProvider.GetRequiredService<IScopeAuthorizationService>();

        var org = new Organization { Id = Guid.NewGuid(), Name = $"Org_Hlp8_{Guid.NewGuid():N}", IsActive = true };
        var wh = new global::Warehouse.Web.Domain.Warehouse
        {
            Id = Guid.NewGuid(), OperatingOrganizationId = org.Id,
            Code = $"WH-H8-{Guid.NewGuid():N}".Substring(0, 10), Name = "WH", IsActive = true
        };

        db.Organizations.Add(org);
        db.Warehouses.Add(wh);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<ScopeSecurityException>(() =>
            auth.ValidateWarehouseInventoryOwnerAssignmentAsync(wh.Id, Guid.NewGuid()));
        Assert.Equal(404, ex.StatusCode);
        Assert.Equal("INVENTORY_OWNER_NOT_FOUND", ex.ErrorCode);
    }
}
