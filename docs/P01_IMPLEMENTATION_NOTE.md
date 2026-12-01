# P01 Implementation Note: Facility and Stock Identity & Identity Security Architecture

**Phase:** P01 â€” Facility and Stock Identity
**Branch:** `p01/facility-stock-identity`
**Date:** 2026-11-27
**Status:** Security Hardened, Implemented, and Formally Verified against PostgreSQL 19

---

## 1. Executive Summary

This implementation note records the domain design, architectural boundaries, security enforcement, database schema migrations, authentication/authorization pipeline refactoring, and unresolved business decisions implemented for **P01 â€” Facility and Stock Identity**.

Following a critical security review, the identity and authentication foundation was refactored:
- Client-controlled identity headers (`X-User-Id`, `X-User-Name`) were removed from `UserContext`.
- Identity resolution is exclusively derived from an authenticated `ClaimsPrincipal`.
- Server-configured Development identity handler (`DevIdentityAuthHandler`) resolves a configured user from ASP.NET Core configuration (`DevIdentity:TestUserId`) and validates the user against the PostgreSQL `platform_users` table.
- In Production, `FailClosedAuthenticationHandler` ensures that protected endpoints fail closed with HTTP 401 Unauthorized when no trusted external scheme (JWT, OIDC) is configured.
- Group-level authorization boundary (`group.RequireAuthorization()`) was applied across all `/api/v1` P01 endpoints.
- User-management endpoints (`POST /api/v1/users`, `GET /api/v1/users`, `GET /api/v1/users/{id}`) were secured and restricted to authenticated callers, preventing privilege escalation.
- Organization creation calls `GetRequiredUserAsync()` before granting initial Administrator membership to prevent unauthenticated privilege escalation.
- All P00 baseline routes (`/health/live`, `/health/ready`, `/api/v1/platform`) remain unauthenticated and preserved.

---

## 2. Authentication & Identity Security Architecture

### 2.1 The Authentication vs Authorization Distinction

The system enforces a clean separation of concerns:
- **Authentication (Who is the caller?):**
  Established at the HTTP pipeline boundary via ASP.NET Core authentication middleware (`app.UseAuthentication()`). Resolves claims from a verified token/credential into a `ClaimsPrincipal`.
- **Authorization (What is the caller allowed to do?):**
  Enforced at two levels:
  1. *Endpoint boundary:* `RequireAuthorization()` ensures only authenticated callers access P01 routes.
  2. *Domain/Tenant boundary:* `IScopeAuthorizationService` validates active organization memberships, explicit warehouse access grants, grant expiration, and inventory-owner relationships.

### 2.2 UserContext Refactoring

`src/Warehouse.Web/Security/UserContext.cs` was refactored:
- **Zero Trust in Request Headers:** Removed all reads of `X-User-Id` and `X-User-Name`. An HTTP caller can never dictate their own identity.
- **Claims-Based Identity Extraction:** Reads `ClaimTypes.NameIdentifier` or `sub` from `HttpContext.User`.
- **Database Identity Validation:** `GetRequiredUserAsync()` queries PostgreSQL `platform_users` using the resolved GUID. If the identity does not exist in the database, it throws `ScopeSecurityException(401, "UNAUTHORIZED")`. If the user is inactive (`IsActive = false`), it throws `ScopeSecurityException(403, "USER_INACTIVE")`.
- **Per-Request Caching:** The resolved `PlatformUser` entity is cached for the lifetime of the request.

### 2.3 Development Environment Identity Mechanism

In Development (`IWebHostEnvironment.IsDevelopment()`):
- Registered scheme: `DevIdentityAuthHandler` (`DevIdentity`).
- **Configuration Key:** `DevIdentity:TestUserId` (set via `appsettings.Development.json` or `.NET User Secrets`).
- **Selection & Validation:** The handler reads the configured GUID from server configuration and queries `WarehouseDbContext.PlatformUsers`. If the user exists in PostgreSQL, an authenticated `ClaimsPrincipal` is constructed, regardless of active status.
- **Failure Modes:**
  - If `DevIdentity:TestUserId` is missing, empty, or unparseable: Fails safely with HTTP 401 Unauthorized (`AuthenticateResult.Fail()`).
  - If the configured user ID is not found in the database: Fails safely with HTTP 401 Unauthorized (`AuthenticateResult.Fail()`).
  - If the configured user exists but is deactivated (`IsActive = false`): Authentication succeeds, but domain/authorization resolution (`UserContext.GetRequiredUserAsync()`) immediately throws `ScopeSecurityException(403, "USER_INACTIVE")`, returning HTTP 403 Forbidden.
  - If the caller sends `X-User-Id`, `X-User-Name`, or query parameters: They are completely ignored; identity remains strictly pinned to the server configuration.
- **Isolation:** This handler is never registered in Production.

### 2.4 Production Fail-Closed Behavior

In Production (`ASPNETCORE_ENVIRONMENT=Production`):
- `DevIdentityAuthHandler` is NOT registered.
- Registered scheme: `FailClosedAuthenticationHandler` (`ProductionFailClosed`).
- The handler returns `AuthenticateResult.NoResult()` and sets HTTP 401 Unauthorized on challenge.
- Protected endpoints (`/api/v1/*`) reject unauthenticated requests with HTTP 401 Unauthorized.
- No default identity is assumed; no fallback to headers exists.
- The pipeline remains open for future JWT Bearer or OpenID Connect (OIDC) integration without structural changes.

### 2.5 User Management and Privilege Escalation Safeguards

- `POST /api/v1/users`: Restricted to active Administrators of at least one organization (`scopeAuth.AuthorizeAdminAccessAsync()`). Wrapped in an EF Core database transaction with audit logging.
- `GET /api/v1/users`: Scoped to administered organizations. Ordinary non-admin users cannot enumerate users globally (HTTP 403 Forbidden). Returns users belonging to organizations the caller administers, plus the caller.
- `GET /api/v1/users/{id}`: Ordinary users may view their own user profile (`caller.Id == id`). Viewing another user requires the caller to be an active Administrator of an organization to which the target user belongs. Cross-tenant or unrelated user lookups return HTTP 403 Forbidden.
- **Organization Creation & Administrator Scoping:** `POST /api/v1/organizations` follows the self-service tenant registration pattern. The authenticated caller is automatically assigned the `Administrator` role *only* for the newly created organization. It does not grant cross-organization access or system-wide privileges.
- **Warehouse Grant and Role Validations:**
  - `POST /api/v1/organizations/{orgId}/memberships` & `PUT`: Verifies target user exists, verifies target user is active (`TARGET_USER_INACTIVE` -> 400), and validates role against `ValidOrganizationRoles` (`Administrator`, `WarehouseAdmin`, `InventoryManager`, `Operator`, `Auditor`, `Viewer`).
  - `POST /api/v1/warehouses/{warehouseId}/grants`: Verifies caller is an Administrator on the warehouse's operating organization, verifies target user exists, verifies target user is active (`TARGET_USER_INACTIVE` -> 400), verifies target user holds an active membership in the warehouse's operating organization (`TARGET_USER_NOT_ORGANIZATION_MEMBER` -> 400), and validates role against `ValidWarehouseRoles` (`WarehouseAdmin`, `InventoryManager`, `Operator`, `Auditor`, `Viewer`).

### 2.6 Atomic Business Mutations & Audit Log Integrity

- **Database Transaction Atomicity:** All 17 mutation handlers in `MasterDataEndpoints.cs` execute inside explicit EF Core transactions (`await using var tx = await db.Database.BeginTransactionAsync(ct); ... await tx.CommitAsync(ct);`). Of these 17 mutation handlers, 16 domain master-data handlers write to `master_data_audit_logs` within the same transaction (`auditLog.LogChangeAsync`); if audit logging fails, the transaction rolls back and prevents orphaned master-data changes. The remaining mutation handler (`POST /users`, line 39) uses its own explicit transaction solely to persist the `PlatformUser` record and does not write a master-data audit log record. (`POST /items/{itemId:guid}/convert`, line 1224, is a read-only UOM calculation query without database mutation or transaction.)
- **Audit Actor Integrity:** `AuditLogService.cs` always resolves the actor via `await _userContext.GetRequiredUserAsync()`. `ActorId` and `ActorUsername` are sourced directly from the validated `PlatformUser` entity. Request bodies cannot override or inject audit actor identity. Historical audit records cannot be modified or deleted via any endpoint.
- **Historical Master-Data Version Preservation:** Not implemented in P01; entity updates modify state in-place while recording an append-only audit log entry. Full historical version preservation (such as temporal tables or effective-dated entity snapshots) requires a separate product/architecture decision.
- **Warehouse-Filtered Audit Queries:**
  - `GET /api/v1/audit/master-data?organizationId={orgId}&warehouseId={warehouseId}`:
    - Verifies warehouse exists (404) and is active (403).
    - Verifies warehouse belongs to `organizationId` (mismatches return HTTP 400 Bad Request `WAREHOUSE_ORGANIZATION_MISMATCH`).
    - Verifies caller has an active warehouse grant / role.
    - Prevents unauthorized cross-warehouse or cross-tenant audit log inspection.

### 2.7 Tracking Policy & Shelf-Life Guards
- **Negative Shelf-Life Guard:** Both item creation (`POST /inventory-owners/{ownerId}/items`) and item update (`PUT /inventory-owners/{ownerId}/items/{itemId}`) explicitly validate that `ShelfLifeDays >= 0`. Any negative value is rejected with HTTP 400 Bad Request (`Shelf life days cannot be negative.`).
- **Tracking Policy Storage:** `LotTrackingPolicy`, `SerialTrackingPolicy`, and `ExpiryTrackingPolicy` default to `"None"` when null. Explicit enum or whitelist validation is deferred pending product resolution of open question WM-OQ-02.

### 2.8 UOM Conversion & Precision Guardrails
- **Input Validation:** Conversion creation (`POST /items/{itemId}/conversions`) guards against blank `FromUom` or `ToUom`, rejects identical unit conversions (`FromUom == ToUom`), and requires `Multiplier > 0`.
- **Arithmetic Precision:**
  - Direct conversion: `quantity * multiplier` without intermediate rounding.
  - Inverse conversion: `decimal.Round(quantity / multiplier, 6, MidpointRounding.AwayFromZero)`.
  - Base-UOM intermediate paths: `decimal.Round(quantity / fromBase.Multiplier, 6, MidpointRounding.AwayFromZero) * toBase.Multiplier`.
- **Known Precision Limitations:** Fractions with recurring representations (e.g. 1/12) exhibit round-trip quantity loss (e.g., 1 EA -> 0.083333 DOZ -> 0.999996 EA). This behavior is documented and covered by regression tests pending formal decision on remainder tracking in WM-OQ-02.

### 2.9 Facility Assignment & Cross-Tenant Access Helper
- **Assignment Scope:** `InventoryOwnerWarehouseAssignment` links inventory owners to authorized physical warehouses.
- **Scope Authorization Helper:** `ValidateWarehouseInventoryOwnerAssignmentAsync(warehouseId, ownerId)` validates warehouse and owner existence, verifies both are active, and checks that either owner is in the same operating organization or holds an active explicit assignment. This helper is verified and reserved for cross-organization 3PL flows.

---

## 3. Implemented Domain Model & Persistence

The relational data model was implemented in `WarehouseDbContext` using Entity Framework Core 10 on PostgreSQL (`warehouse_p01`), backed by incremental migration `20261127085520_P01_FacilityAndStockIdentity`.

### Implemented Entities

1. **`PlatformUser` (`platform_users`)**:
   - Identity across organizations.
   - Fields: `Id` (UUID PK), `Username` (unique, varchar 100), `DisplayName` (varchar 200), `Email` (varchar 200), `IsActive` (bool), `CreatedAtUtc` (timestamptz).

2. **`OrganizationMembership` (`organization_memberships`)**:
   - Associates platform users with authorized organizations and assigned roles.
   - Fields: `Id` (UUID PK), `OrganizationId` (FK), `UserId` (FK), `Role` (varchar 50), `IsActive` (bool), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(OrganizationId, UserId)`.

3. **`WarehouseAccessGrant` (`warehouse_access_grants`)**:
   - Enforces explicit facility access grants per user.
   - Fields: `Id` (UUID PK), `WarehouseId` (FK), `UserId` (FK), `GrantedRole` (varchar 50), `IsActive` (bool), `GrantedAtUtc` (timestamptz), `ExpiresAtUtc` (timestamptz, nullable).
   - Constraints: Unique constraint on `(WarehouseId, UserId)`.

4. **`InventoryOwner` (`inventory_owners`)**:
   - Distinguishes warehouse-operating organizations from client/inventory-owning organizations (supporting distributor and future 3PL profiles).
   - Fields: `Id` (UUID PK), `OrganizationId` (FK), `Code` (varchar 50), `Name` (varchar 200), `IsActive` (bool), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(OrganizationId, Code)`.

5. **`InventoryOwnerWarehouseAssignment` (`inventory_owner_warehouse_assignments`)**:
   - Governs which warehouses an inventory owner's goods may reside in.
   - Fields: `Id` (UUID PK), `InventoryOwnerId` (FK), `WarehouseId` (FK), `IsActive` (bool), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(InventoryOwnerId, WarehouseId)`.

6. **`WarehouseZone` (`warehouse_zones`)**:
   - Functional zones within a warehouse (Standard, Quarantine, Pick, Bulk, Receiving, Dispatch).
   - Fields: `Id` (UUID PK), `WarehouseId` (FK), `Code` (varchar 50), `Name` (varchar 200), `ZoneType` (varchar 50), `IsActive` (bool), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(WarehouseId, Code)`.

7. **`WarehouseBin` (`warehouse_bins`)**:
   - Storage locations/bins with dimensional, capacity, and status controls.
   - Fields: `Id` (UUID PK), `WarehouseId` (FK), `ZoneId` (FK, nullable), `Code` (varchar 50), `Aisle`, `Rack`, `Shelf`, `Position`, `BinType`, `CapacityMaxVolume` (numeric 18,4), `CapacityMaxWeight` (numeric 18,4), `IsActive` (bool), `IsLocked` (bool), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(WarehouseId, Code)`.

8. **`Item` (`items`)**:
   - Ownership-aware item master with stable internal identifier (`Id`) and ownership-scoped SKU uniqueness.
   - Fields: `Id` (UUID PK), `InventoryOwnerId` (FK), `Sku` (varchar 100), `Name` (varchar 200), `Description` (varchar 1000), `BaseUom` (varchar 20), `LotTrackingPolicy`, `SerialTrackingPolicy`, `ExpiryTrackingPolicy`, `ShelfLifeDays` (int, nullable), `IsActive` (bool), `CreatedAtUtc` (timestamptz), `UpdatedAtUtc` (timestamptz, nullable).
   - Constraints: Unique constraint on `(InventoryOwnerId, Sku)`. Allows independent owners (e.g., DA and DB) to share SKU `MAT-1` without collision.

9. **`ItemUomConversion` (`item_uom_conversions`)**:
   - Unit of measure conversion configuration supporting decimal precision (`numeric(18,6)`).
   - Fields: `Id` (UUID PK), `ItemId` (FK), `FromUom` (varchar 20), `ToUom` (varchar 20), `Multiplier` (numeric 18,6), `IsActive` (bool), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(ItemId, FromUom, ToUom)`.

10. **`ItemIdentifier` (`item_identifiers`)**:
    - Governed barcodes, GTINs, customer codes, and label mappings.
    - Fields: `Id` (UUID PK), `ItemId` (FK), `IdentifierType` (varchar 50), `Value` (varchar 100), `Uom` (varchar 20, nullable), `IsActive` (bool), `CreatedAtUtc` (timestamptz).
    - Constraints: Unique constraint on `(ItemId, IdentifierType, Value)`.

11. **`MasterDataAuditLog` (`master_data_audit_logs`)**:
    - Immutable audit trail recording actor, action, entity, before/after state diff, and timestamp for all governed master data changes.
    - Fields: `Id` (UUID PK), `OrganizationId` (UUID), `WarehouseId` (UUID, nullable), `EntityType`, `EntityId`, `Action`, `ActorId` (UUID, nullable), `ActorUsername` (varchar 100), `TimestampUtc` (timestamptz), `ChangeDetailsJson` (text), `Reason` (varchar 500, nullable).
    - Indexes on `(OrganizationId, EntityType, EntityId)` and `TimestampUtc`.

---

## 4. API Endpoints Reference

All master-data routes are versioned under `/api/v1` and protected by `RequireAuthorization()`:

| Area | Method & Route | Auth Required | Description |
|---|---|:---:|---|
| **Public P00** | `GET /health/live` | No | Liveness probe (operational without DB) |
| | `GET /health/ready` | No | Readiness probe (verifies PostgreSQL) |
| | `GET /api/v1/platform` | No | Platform metadata (P00, foundation, 0.1.0) |
| **Users** | `POST /api/v1/users` | Yes | Register platform user (authenticated actor required) |
| | `GET /api/v1/users` | Yes | List platform users |
| | `GET /api/v1/users/{id}` | Yes | Get user by ID |
| **Organizations** | `POST /api/v1/organizations` | Yes | Create organization (assigns caller as Admin) |
| | `GET /api/v1/organizations` | Yes | List authorized organizations for caller |
| | `GET /api/v1/organizations/{id}` | Yes | Get organization details (requires membership) |
| | `POST /api/v1/organizations/{id}/memberships` | Yes | Assign user membership and role (Admin required) |
| | `GET /api/v1/organizations/{id}/memberships` | Yes | List members and roles |
| | `PUT /api/v1/organizations/{id}/memberships/{userId}` | Yes | Update role or active status (Admin required) |
| **Warehouses** | `POST /api/v1/organizations/{orgId}/warehouses` | Yes | Create warehouse under organization |
| | `GET /api/v1/organizations/{orgId}/warehouses` | Yes | List warehouses within scope |
| | `GET /api/v1/warehouses/{id}` | Yes | Get warehouse (requires explicit grant) |
| | `POST /api/v1/warehouses/{id}/grants` | Yes | Create warehouse access grant |
| | `GET /api/v1/warehouses/{id}/grants` | Yes | List warehouse access grants |
| | `DELETE /api/v1/warehouses/{id}/grants/{userId}` | Yes | Revoke warehouse access grant |
| **Facility Structure** | `POST /api/v1/warehouses/{warehouseId}/zones` | Yes | Create warehouse zone |
| | `GET /api/v1/warehouses/{warehouseId}/zones` | Yes | List warehouse zones |
| | `POST /api/v1/warehouses/{warehouseId}/bins` | Yes | Create warehouse bin/location |
| | `GET /api/v1/warehouses/{warehouseId}/bins` | Yes | Query bins with filters |
| | `GET /api/v1/warehouses/{warehouseId}/bins/{binId}` | Yes | Get bin details |
| | `PUT /api/v1/warehouses/{warehouseId}/bins/{binId}` | Yes | Update bin / lock status / attributes (audited) |
| **Inventory Owners** | `POST /api/v1/organizations/{orgId}/inventory-owners` | Yes | Create inventory owner (DA, DB, etc.) |
| | `GET /api/v1/organizations/{orgId}/inventory-owners` | Yes | List inventory owners |
| | `GET /api/v1/inventory-owners/{id}` | Yes | Get inventory owner details |
| | `POST /api/v1/inventory-owners/{ownerId}/warehouse-assignments` | Yes | Assign owner to warehouse |
| | `GET /api/v1/inventory-owners/{ownerId}/warehouse-assignments` | Yes | List warehouse assignments |
| **Item Master** | `POST /api/v1/inventory-owners/{ownerId}/items` | Yes | Create ownership-aware item |
| | `GET /api/v1/inventory-owners/{ownerId}/items` | Yes | List items (scoped, paged) |
| | `GET /api/v1/inventory-owners/{ownerId}/items/{itemId}` | Yes | Get item details |
| | `PUT /api/v1/inventory-owners/{ownerId}/items/{itemId}` | Yes | Update item / policies (audited) |
| **UOM Conversions** | `POST /api/v1/items/{itemId}/conversions` | Yes | Add UOM conversion |
| | `GET /api/v1/items/{itemId}/conversions` | Yes | List conversions for item |
| | `POST /api/v1/items/{itemId}/convert` | Yes | Convert quantity using decimal math |
| **Identifiers** | `POST /api/v1/items/{itemId}/identifiers` | Yes | Add barcode or label mapping |
| | `GET /api/v1/items/{itemId}/identifiers` | Yes | List item identifiers |
| | `DELETE /api/v1/items/{itemId}/identifiers/{id}` | Yes | Delete identifier (audited) |
| **Audit Logs** | `GET /api/v1/audit/master-data` | Yes | Query master-data audit logs (paged) |

---

## 5. Unresolved Business Decisions & Remaining Limitations

The following items are explicitly documented as **provisional decisions awaiting mentor/product confirmation**:

1. **WM-OQ-02 Tracking Policy Vocabulary (PROVISIONAL):**
   - The authoritative Product Bible (Set 01 Â§ 3) identifies tracking policy value vocabulary as open question WM-OQ-02.
   - Current implementation defaults `LotTrackingPolicy`, `SerialTrackingPolicy`, and `ExpiryTrackingPolicy` to `"None"` and stores string values (max 50 chars), while strictly rejecting negative `ShelfLifeDays`.
   - The formal closed enum vocabulary (e.g. `None`, `Optional`, `Mandatory`) is not yet codified by product owners and remains provisional.
2. **WM-OQ-02 UOM Rounding and Remainder Tracking (PROVISIONAL):**
   - Direct unit conversions execute via `quantity * multiplier` without rounding.
   - Inverse conversions and intermediate base-UOM divisions evaluate to 6 decimal places using `decimal.Round(..., 6, MidpointRounding.AwayFromZero)`.
   - Fractions with non-terminating decimal representations (e.g., 1/12 DOZ -> EA) exhibit documented round-trip precision loss (e.g. 0.083333 Ã— 12 = 0.999996).
   - Implementation of formal remainder tracking or alternative rounding algorithms awaits product/mentor confirmation under WM-OQ-02.
3. **WM-OQ-01 Detailed Cross-Organization 3PL Workflows (PROVISIONAL):**
   - Data entities (`InventoryOwnerWarehouseAssignment`) and scope authorization helpers (`ValidateWarehouseInventoryOwnerAssignmentAsync`) exist and are verified by automated tests.
   - Detailed multi-facility, cross-organization 3PL consignment and client onboarding workflows remain provisional pending business operations approval.
4. **Production Authentication Scheme:**
   - Production environment fails closed via `FailClosedAuthenticationHandler` (returning HTTP 401 Unauthorized for all protected endpoints).
   - Integration with an external Identity Provider (JWT Bearer, OAuth2/OIDC, or corporate SSO) is required prior to production deployment.
5. **Role Catalogue & Granular Permissions:**
   - Roles currently supported: `Administrator`, `WarehouseAdmin`, `InventoryManager`, `Operator`, `Auditor`, `Viewer`.
   - Granular claim-based capability permissions vs coarse role strings remain subject to future phase governance.
6. **Active Tenant Selection:**
   - Multi-tenant users currently select target organizations via route/query parameters. A global tenant context header or claim-based session token remains to be finalized.
7. **Warehouse Grant Expiry Lifecycle:**
   - Expiration dates (`ExpiresAtUtc`) are checked on access, but automated expiration notifications or background revocation jobs remain unconfigured.
8. **Site-level Overrides:**
   - Item tracking policies (lot/serial/expiry) are defined at the item master level. Facility-specific overrides are deferred until warehouse-level override authorization rules are approved.

---

## 6. Verification Evidence

### 6.1 Test Suite Results
- **Command:** `dotnet test Warehouse.slnx -c Release`
- **Outcome:** **Total tests: 86 | Passed: 86 | Failed: 0 | Skipped: 0** (Time: ~3-5s)
- **Test Suite Files & Method Distribution:**
  - `tests/Warehouse.Tests/P01FacilityAndStockIdentityTests.cs`: 50 test methods (Categories 1â€“12)
  - `tests/Warehouse.Tests/P01AdditionalTests.cs`: 36 test methods (Categories 13â€“18)
  - `tests/Warehouse.Tests/TestAuthHandler.cs`: Test authentication infrastructure helper
  - **Total:** 86 automated test methods across 2 test fixture files (100% pass rate against live PostgreSQL)
- **Categories Verified:**
  1. **P00 Baseline Preservation (2 tests):** `/health/live`, `/health/ready`, `/api/v1/platform` metadata, verification that no stock-on-hand tables exist in P01.
  2. **Comprehensive P01 Domain Flow (3 tests):** Complete facility and stock identity flow, inactive warehouse access denial, concurrent audit logging on PostgreSQL.
  3. **Authentication Security (7 tests):** Development identity resolution, unknown user rejection, rejection of caller attempts to impersonate via `X-User-Id` or `X-User-Name`, combined header spoofing rejection, inactive user rejection (403), malformed GUID rejection.
  4. **Server-Configured Dev Identity Handler (4 tests):** Verification that `DevIdentityAuthHandler` resolves `DevIdentity:TestUserId`, fails safely when configuration is missing (401), rejects unknown database users (401), and rejects deactivated users (403).
  5. **API Authorization Boundaries (7 tests):** Unauthenticated requests to `/api/v1/users`, `/api/v1/organizations`, `/api/v1/warehouses`, `/api/v1/items`, and `/api/v1/audit` return 401; P00 health and platform routes remain accessible anonymously.
  6. **Production Fail-Closed (2 tests):** Verified that under `ASPNETCORE_ENVIRONMENT=Production`, all protected endpoints return 401 and public P00 routes remain operational.
  7. **Scope Security Controls (6 tests):** Cross-organization access denied (403), unauthorized warehouse access denied (403), expired warehouse grant denied (403), inactive user denied (403), inventory owner boundaries enforced (403), authorized workflows continue to work.
  8. **Audit Integrity (3 tests):** Audit actor matches authenticated user, client cannot forge audit actor identity via headers, unauthenticated requests cannot create audit records.
  9. **Warehouse-Filtered Audit Authorization (5 tests):** Authorized user succeeds with 200 OK; missing warehouse grant returns 403; foreign user returns 403; organization-warehouse mismatch returns 400 Bad Request; org-level query without warehouse filter succeeds with 200 OK.
  10. **Business Changes & Audit Write Atomicity (1 test):** Verified via failure injection (`FailingAuditLogService`) that when audit logging fails, the EF Core transaction rolls back and the business mutation is NOT persisted to PostgreSQL.
  11. **User Management Authorization (5 tests):** Ordinary users cannot enumerate users (403); ordinary users cannot create users (403); Administrators can create and list users in their organization; ordinary users can retrieve their own profile (200 OK); cross-organization user lookups are rejected (403).
  12. **Role Validation and Preconditions (5 tests):** Membership rejects inactive target users (400); membership rejects invalid roles (400); warehouse grant rejects inactive target users (400); warehouse grant rejects target users lacking organization membership (400); warehouse grant rejects invalid roles (400).
  13. **Inventory Owner Warehouse Assignments (9 tests):** Same-org assignment works; cross-org without assignment denied; cross-org with active assignment allowed; inactive assignments listed; inactive assignment reactivation; unauthorized operator assignment denied; duplicate active assignment rejected (409 Conflict); unauthorized user reading assignments denied (403); unauthorized user reactivating assignment denied (403).
  14. **Tracking Policy & Shelf-Life Validation (3 tests):** Negative shelf-life rejected on item create (400); negative shelf-life rejected on item update (400); zero shelf-life accepted.
  15. **UOM Conversion Precision & Guardrails (9 tests):** Identity conversion; direct conversion integer multiplication without rounding; inverse conversion round-trip documented; fractional inverse precision loss documented; inactive conversion ignored; missing conversion path returns 400; non-positive multiplier rejected (400); same-unit conversion rejected (400); duplicate conversion with padded whitespace rejected (409 Conflict).
  16. **SKU Uniqueness & Partitioning (5 tests):** Same SKU across different inventory owners allowed; duplicate SKU within same owner rejected (409); cross-owner item retrieval forbidden (404/403); database unique index enforces uniqueness at PostgreSQL engine level; duplicate SKU with padded whitespace rejected (409 Conflict).
  17. **Persistence Integrity & Change Capture (2 tests):** Explicit EF Core transactions commit business entity and audit log atomically; item update audit capture records complete before and after state diff.
  18. **Direct Scope Authorization Helper Tests (8 tests):** `ValidateWarehouseInventoryOwnerAssignmentAsync` verified for same-org inherent access, cross-org with active assignment, cross-org unassigned 403, inactive warehouse 403, inactive owner 403, inactive assignment 403, non-existent warehouse 404, and non-existent owner 404.

### 6.2 Evidence Index Mapping

The following index maps each acceptance check to its verified test method, expected outcome, observed outcome, and line reference:

| Check ID | Requirement / Area | Test Method | Source Line | Expected Result | Observed Result | Evidence Reference |
|---|---|---|:---:|---|---|---|
| **CHK-01** | Multi-Tenant Org Boundary | `Auth17_Cross_Organization_Access_Denied` | Line 955 | HTTP 403 Forbidden | HTTP 403 Forbidden | `P01FacilityAndStockIdentityTests.cs` |
| **CHK-02** | Warehouse Facility Boundary | `Auth18_Unauthorized_Warehouse_Access_Denied` | Line 966 | HTTP 403 Forbidden | HTTP 403 Forbidden | `P01FacilityAndStockIdentityTests.cs` |
| **CHK-03** | Expired Warehouse Grant | `Auth19_Expired_Warehouse_Grant_Is_Denied` | Line 978 | HTTP 403 Forbidden | HTTP 403 Forbidden | `P01FacilityAndStockIdentityTests.cs` |
| **CHK-04** | Inventory Owner Boundary | `Auth21_Inventory_Owner_Boundary_Enforced` | Line 1028 | HTTP 403 Forbidden | HTTP 403 Forbidden | `P01FacilityAndStockIdentityTests.cs` |
| **CHK-05** | Shared SKU Across Owners | `Sku_Same_Sku_Under_Different_Owners_Permitted` | Line 922 | HTTP 201 Created | HTTP 201 Created | `P01AdditionalTests.cs` |
| **CHK-06** | Duplicate SKU Within Owner | `Sku_Duplicate_Within_Same_Owner_Rejected` | Line 968 | HTTP 409 Conflict | HTTP 409 Conflict | `P01AdditionalTests.cs` |
| **CHK-07** | Non-Negative Shelf Life | `TrackingPolicy_Negative_ShelfLife_On_Create_Rejected` | Line 482 | HTTP 400 Bad Request | HTTP 400 Bad Request | `P01AdditionalTests.cs` |
| **CHK-08** | Positive UOM Multiplier | `Uom_Zero_Multiplier_Rejected_At_Creation` | Line 773 | HTTP 400 Bad Request | HTTP 400 Bad Request | `P01AdditionalTests.cs` |
| **CHK-09** | Same-Unit UOM Guard | `Uom_SameUnit_Conversion_Rejected_At_Creation` | Line 818 | HTTP 400 Bad Request | HTTP 400 Bad Request | `P01AdditionalTests.cs` |
| **CHK-10** | Transactional Audit Rollback | `Atomic_Business_Mutation_Rolls_Back_When_Audit_Fails` | Line 1349 | HTTP 500 & DB Rollback | HTTP 500 & DB Rollback | `P01FacilityAndStockIdentityTests.cs` |
| **CHK-11** | Audit Actor Tamper Guard | `Auth24_Client_Cannot_Forge_Audit_Actor` | Line 1122 | HTTP 201 (Actor Pinned) | HTTP 201 (Actor Pinned) | `P01FacilityAndStockIdentityTests.cs` |
| **CHK-12** | Impersonation Header Block | `Auth3_XUserId_Header_Cannot_Impersonate` | Line 507 | HTTP 401 Unauthorized | HTTP 401 Unauthorized | `P01FacilityAndStockIdentityTests.cs` |
| **CHK-13** | Production Fail-Closed | `Auth8_9_Production_Protected_Endpoints_Return_401` | Line 863 | HTTP 401 Unauthorized | HTTP 401 Unauthorized | `P01FacilityAndStockIdentityTests.cs` |
| **CHK-14A** | P00 Health Probe Preservation | `Check11_P00_Endpoints_Still_Work` | Line 104 | HTTP 200 OK (Live/Ready) | HTTP 200 OK (Live/Ready) | `P01FacilityAndStockIdentityTests.cs` |
| **CHK-14B** | P01 Platform Metadata | `Check11_P00_Endpoints_Still_Work` | Line 104 | HTTP 200 OK (Phase P01) | HTTP 200 OK (Phase P01) | `P01FacilityAndStockIdentityTests.cs` |
| **CHK-15** | Stock-on-Hand Schema Absence | `Check12_No_Stock_On_Hand_Exists_In_P01` | Line 127 | Relational Tables Absent | Relational Tables Absent | `P01FacilityAndStockIdentityTests.cs` |

### 6.3 Multi-Tenant Fixture Verification

Three test fixtures exercise P01 multi-tenant, facility, and inventory-owner isolation controls:

**Fixture A — Comprehensive P01 Flow (`Check01_To_Check10_Comprehensive_P01_Facility_And_Stock_Identity_Flow`, lines 144–376, `P01FacilityAndStockIdentityTests.cs`):**
- **Organizations:** `ORG-D Regional Distributor` (created by `adminUser`); `ORG-Foreign Logistics` (created by `foreignUser`)
- **Warehouses:** `W-A` (`"Warehouse Alpha"`) and `W-B` (`"Warehouse Beta"`), both created under `ORG-D`
- **Inventory Owners:** `DA` (`"Distributor Owner DA"`, under `ORG-D`); `DB` (`"Foreign Owner DB"`, under `ORG-Foreign`)
- **Users & Grants:** `adminUser` (Administrator of `ORG-D`, granted warehouses on creation), `clerkUser` (Operator member in `ORG-D`, granted access to `W-A` only, later revoked), `foreignUser` (Administrator of `ORG-Foreign`)

Verified scenarios in Fixture A:
1. **Shared SKU Partitioning:** Both `DA` and `DB` created item SKU `MAT-1` (HTTP 201 Created), with distinct `Id` values and independent tracking policies (`Mandatory` vs `None`).
2. **Duplicate SKU Collision:** Creating a duplicate SKU `MAT-1` under `DA` returned HTTP 409 Conflict.
3. **Warehouse Grant Isolation & Revocation:** `clerkUser` accessed `W-A` (HTTP 200 OK), was denied access to `W-B` (HTTP 403 Forbidden), and was denied access to `W-A` after grant deletion (HTTP 403 Forbidden).
4. **Cross-Organization & Cross-Owner Denial:** `foreignUser` was denied reading `ORG-D` (HTTP 403 Forbidden), reading `W-A` (HTTP 403 Forbidden), reading `DA`'s item (HTTP 403 Forbidden), and updating `DA`'s item (HTTP 403 Forbidden).

**Fixture B — Scope Security Tests (`SeedBaseScenarioAsync`, lines 913–949, and isolated tests in `ScopeSecurityTests`, `P01FacilityAndStockIdentityTests.cs`):**
- **Base Scenario (`SeedBaseScenarioAsync`):** Organizations `ORG-D-{guid}` (`admin`) and `ORG-F-{guid}` (`foreign`); one warehouse `WH-{guid}` under `ORG-D-{guid}`; `clerk` (Operator member in `ORG-D-{guid}` without a warehouse grant).
- **CHK-01 (`Auth17`):** `foreignClient` denied access to `ORG-D-{guid}` (HTTP 403 Forbidden).
- **CHK-02 (`Auth18`):** `clerkClient` (no warehouse grant) denied access to `WH-{guid}` (HTTP 403 Forbidden).
- **CHK-03 (`Auth19`):** Uses a dedicated fixture (`Org_Exp_{guid}`, `WH-EXP-{guid}`) with an already-expired `ExpiresAtUtc` grant; access returns HTTP 403 Forbidden.
- **CHK-04 (`Auth21`):** Creates owner `OWNER-DA` and item `SKU-21` under `ORG-D-{guid}`; `foreignClient` denied reading `OWNER-DA`'s item (HTTP 403 Forbidden).

**Fixture C — SKU Partitioning & Cross-Org Owner Assignment (`P01AdditionalTests.cs`):**
- **CHK-05 (`Sku_Same_Sku_Under_Different_Owners_Permitted`, lines 922–962):** Uses `orgA` (`SkuOrgA_{guid}`) / `ownerA` (`Owner A`, code `OA-{6}`) and `orgB` (`SkuOrgB_{guid}`) / `ownerB` (`Owner B`, code `OB-{6}`); both create SKU `MAT-SHARED` (HTTP 201 Created) with distinct `Item.Id` values.
- **CHK-06 (`Sku_Duplicate_Within_Same_Owner_Rejected`, lines 968–994):** Uses `org` (`SkuDupOrg_{guid}`) / `owner` (`Dup Owner`, code `DUP-{6}`); first `MAT-DUP` returns HTTP 201 Created, duplicate `MAT-DUP` returns HTTP 409 Conflict.
- **Cross-Owner Read & Cross-Org Assignment Isolation (`Sku_Cross_Owner_Item_Read_Denied`, lines 1033–1065; `InventoryOwnerWarehouseAssignmentTests`, lines 84–177):** Exercises `orgA`/`ownerA` vs `orgB`/`ownerB` (HTTP 403 Forbidden on cross-owner item read and unassigned cross-org warehouse assignment).

### 6.4 Smoke Test Results
- **Command:** `python scripts/smoke.py http://127.0.0.1:5080`
- **Output:**
  `PASS: liveness, platform metadata, UI and assets, warehouse receipt route returns 404`
- **Live Endpoint Checks:**
  - `GET /health/live` -> HTTP 200 `Healthy`
  - `GET /health/ready` -> HTTP 200 `Healthy`
  - `GET /api/v1/platform` -> HTTP 200 `{"product":"Multi-Warehouse Management & Distribution Execution","phase":"P01","profile":"facility-stock-identity","version":"0.1.0"}`
  - `GET /api/v1/users` -> HTTP 401 `Unauthorized` (anonymous access blocked)

### 6.5 Repomix Snapshot Provenance & Audit Artifacts

- **Repomix Tool Version:** `1.19.0` (verified via `npx repomix --version`)
- **Committed HEAD Snapshot (`a3f1108`):**
  - **Path:** `C:\Users\mahes\.gemini\antigravity\brain\f868d25a-9a46-4e86-82db-d26f0be9b63f\scratch\repomix-head-commit-snapshot.md`
  - **Scope:** Generated from a clean `git archive HEAD` export at commit `a3f1108ddba76f534c423be81e626c83393533da` (51 tracked files; excludes `.git`, `bin/`, `obj/`, untracked audit artifacts; contains the **unpatched** committed `scripts/smoke.py`).
  - **SHA-256 Hash:** `BAC6EAB9C75A346BEA4FB1E9859FE855A7DEF73A8A602E0A5A0916C096517D19`
- **Working-Tree Snapshot (includes modified `scripts/smoke.py`):**
  - **Path:** `c:\Users\mahes\Desktop\warehouse anti\Warehouse_Phase_0_dotNET_v0.1.0\repomix-p01-head-snapshot.md`
  - **Scope:** Generated from the working tree (51 tracked files; excludes `P01-SHA256.txt`, `test-failures.txt`, `repomix-output.md`, `bin/**`, `obj/**`, `artifacts/**`; includes the **modified working-tree `scripts/smoke.py`** with `valid_contracts` validation). Note: despite `-head-` in the filename, its contents reflect the modified working tree rather than committed HEAD `a3f1108`.
  - **SHA-256 Hash:** `E96159C79C7926269E0106DFC9768635C191090E190671E372E9BB2306BA1BC8`
- **Earlier Tracked Snapshot (`repomix-p01-sanitized.md`):**
  - **Path:** `c:\Users\mahes\Desktop\warehouse anti\Warehouse_Phase_0_dotNET_v0.1.0\repomix-p01-sanitized.md`
  - **Scope:** 51 tracked files with unpatched `scripts/smoke.py`.
  - **SHA-256 Hash:** `DE63E397EB1E1A2434255E77428D4AF2CD16CAE8793912051B21F19DCA042D62`
- **Historical Baseline Artifact (`P01-SHA256.txt` & `repomix-output.md`):**
  - **Recorded Hash in `P01-SHA256.txt`:** `648624619FFD7A9878AD0DC1E1E1D6B38737982D7A5CE270352E65AE4D1D1E16`
  - **Provenance:** Matches `c:\Users\mahes\Desktop\warehouse anti\Warehouse_Phase_0_dotNET_v0.1.0\Warehouse_Phase_0\repomix-output.md`. Preserved untouched alongside `test-failures.txt`.

---

## 7. Review Readiness Declaration

Implementation and automated verification are complete. The codebase passes all 86 unit and integration tests, enforces all identity and boundary controls, and maintains zero pending EF Core migrations. This implementation note and supporting evidence are prepared and **READY FOR MENTOR REVIEW**.
