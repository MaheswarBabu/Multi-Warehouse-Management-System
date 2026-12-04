# P01 Implementation Note: Facility, Stock Identity & Security Architecture

- **Phase:** P01 — Facility and Stock Identity
- **Branch:** `master`
- **Base Commit:** `f72691fe4b2e557ce45e09b6d60ec7272426597` (+ local P01 correction edits awaiting commit review)
- **Date:** 2026-12-02
- **Status:** P01 Mentor Corrections Implemented and Locally Verified against PostgreSQL 19 — READY FOR MENTOR RE-REVIEW

---

## 1. Executive Summary

This implementation note documents the domain model, security boundaries, EF Core migrations, transactional audit/version history, UOM precision controls, and verification evidence for **P01 — Facility and Stock Identity**.

Following security hardening and P01 mentor correction work:
- Client-controlled identity headers (`X-User-Id`, `X-User-Name`) are ignored; identity resolution comes exclusively from the authenticated `ClaimsPrincipal` (`UserContext.GetRequiredUserAsync`).
- In Development, `DevIdentityAuthHandler` resolves `DevIdentity:TestUserId` against `platform_users`. In Production, `FailClosedAuthenticationHandler` ensures protected routes fail closed with HTTP 401 when no external authentication scheme is configured.
- All `/api/v1` P01 routes enforce `RequireAuthorization()`, tenant/facility/owner scoping (`IScopeAuthorizationService`), and role restrictions (blocking `Viewer` and `Auditor` from operational item, conversion, identifier, and assignment mutations).
- **Historical Master-Data Preservation:** An append-only `MasterDataVersion` (`master_data_versions`) store captures full `jsonb` `PreviousStateJson` / `NewStateJson` snapshots, scope IDs, business keys/labels, actor, timestamp, reason, and monotonic per-entity version numbers atomically with every governed domain mutation, queryable through scoped history endpoints and immutable at both EF Core and PostgreSQL trigger levels.
- **Platform Identity Audit:** User creation (`POST /api/v1/users`) records an append-only `PlatformIdentityAuditLog` (`platform_identity_audit_logs`) entry inside the same database transaction and exposes tenant-scoped `GET /api/v1/audit/identity` for active organization Administrators.
- **UOM Precision & Remainder Transparency:** `UomConversionService.CalculateConversion` uses unrounded rational decimal arithmetic across direct, inverse, and 2-hop `BaseUom` paths, enforces `numeric(18,6)` input scale bounds, rejects negative quantities, and surfaces explicit precision, rounding mode, exactness, and remainder metadata on `ConvertQuantityResponse`.
- All P00 baseline routes (`/health/live`, `/health/ready`, `/api/v1/platform`) remain public and operational without stock-on-hand ledger tables.

---

## 2. Authentication, Security & Integrity Architecture

### 2.1 Authentication vs. Authorization Separation

- **Authentication (`app.UseAuthentication()`):** Establishes the caller `ClaimsPrincipal` at the pipeline boundary (`DevIdentityAuthHandler` in Development; `FailClosedAuthenticationHandler` in Production).
- **Authorization:** Enforced at the route group (`group.RequireAuthorization()`) and inside domain handlers via `IUserContext` and `IScopeAuthorizationService` (active organization memberships, explicit unexpired warehouse grants, and inventory-owner/warehouse scope).

### 2.2 `UserContext` Resolution

`src/Warehouse.Web/Security/UserContext.cs`:
- Reads only `ClaimTypes.NameIdentifier` or `sub` from `HttpContext.User`; headers such as `X-User-Id` and `X-User-Name` are never trusted.
- Queries `WarehouseDbContext.PlatformUsers` for the authenticated user ID: missing user -> `ScopeSecurityException(401, "UNAUTHORIZED")`; inactive user (`IsActive = false`) -> `ScopeSecurityException(403, "USER_INACTIVE")`.

### 2.3 Development Identity vs. Production Fail-Closed Behavior

- **Development (`DevIdentityAuthHandler`):** Resolves `DevIdentity:TestUserId` from configuration/User Secrets against `platform_users`. Missing, unparseable, or unknown user IDs fail with HTTP 401; inactive users are rejected at authorization resolution with HTTP 403.
- **Production (`FailClosedAuthenticationHandler`):** `DevIdentityAuthHandler` is not registered. Protected `/api/v1/*` routes return HTTP 401 until an external JWT/OIDC provider is configured.

### 2.4 User Management, Privilege Escalation Safeguards & Identity Audit

- **Platform Admin vs. Organization Admin Separation:** `POST /api/v1/organizations` preserves self-service tenant registration (granting `"Administrator"` membership *only* on the newly created organization). It never grants `PlatformUser.IsPlatformAdmin`. Conversely, global user creation (`POST /api/v1/users`) requires `caller.IsPlatformAdmin == true` (default `false` for all users created via HTTP; never settable via `CreatePlatformUserRequest`), returning HTTP `403 PLATFORM_ADMIN_REQUIRED` for organization-only `Administrator`, `Operator`, or `Viewer` callers even if they create a new organization.
- **Offline First-Admin Bootstrap & Recovery (Privileged DB Procedure):** No public HTTP bootstrap endpoint exists. Provisioning the initial `IsPlatformAdmin` on a fresh database—or recovering access if the last platform administrator becomes unavailable—is an **operational procedure requiring privileged PostgreSQL database access** by an authorized database operator (without exposing connection strings or credentials in source or config):
  1. Connect via `psql` (`-v target_username='initial_platform_admin'`) as a privileged database operator. (On an empty database, insert the initial `platform_users` row first inside the transaction.)
  2. Execute a parameterized, transaction-safe promotion that verifies the target user exists and is active before updating `IsPlatformAdmin`:
     ```sql
     BEGIN;

     SELECT "Id", "Username", "IsActive", "IsPlatformAdmin"
     FROM platform_users
     WHERE "Username" = :'target_username';

     UPDATE platform_users
     SET "IsPlatformAdmin" = TRUE
     WHERE "Username" = :'target_username'
       AND "IsActive" = TRUE
     RETURNING "Id", "Username", "IsActive", "IsPlatformAdmin";

     COMMIT;
     ```
     *(If 0 rows are returned or `IsActive` is false, execute `ROLLBACK;` instead of `COMMIT;`.)*
  3. **Verify:** Confirm `SELECT "Id", "Username", "IsActive", "IsPlatformAdmin" FROM platform_users WHERE "IsPlatformAdmin" = TRUE;` returns the expected active operator and validate `POST /api/v1/users` (`201 Created`) + `GET /api/v1/audit/identity`.
  4. **Last-Admin Recovery:** Promote an active replacement user using the same `BEGIN; ... COMMIT;` flow and optionally set `"IsActive" = FALSE, "IsPlatformAdmin" = FALSE` on the unavailable account within the same transaction.
- `GET /api/v1/users`: Scoped to users sharing an organization administered by the caller (plus the caller) using case-insensitive `m.Role.ToLower() == "administrator"`. Non-administrators receive HTTP 403 Forbidden.
- `GET /api/v1/users/{id}`: Callers may read their own user record; reading another user requires active case-insensitive `Administrator` membership in an organization to which the target user belongs.
- `GET /api/v1/audit/identity`: Accessible to `caller.IsPlatformAdmin` or active organization `Administrator`s (case-insensitive); org-only administrators are filtered strictly to events involving callers/targets within organizations they administer.
- **Organization & Grant Role Normalization:**
  - `POST /api/v1/organizations`: Assigns initial `Administrator` membership only for the newly created organization.
  - `POST /api/v1/organizations/{orgId}/memberships`, `PUT /api/v1/organizations/{orgId}/memberships/{userId}`, and `POST /api/v1/warehouses/{warehouseId}/grants` normalize valid role strings to canonical casing (`Administrator`, `WarehouseAdmin`, `InventoryManager`, `Operator`, `Auditor`, `Viewer`) at write time while enforcing case-insensitive semantics in authorization and queries.
  - **Operational Role Enforcement:** Item, UOM conversion, identifier, and warehouse-assignment mutations require at least `"Operator"` privileges (`AuthorizeInventoryOwnerAccessAsync` with `requiredRole: "Operator"`), blocking `Viewer` and `Auditor` accounts with HTTP 403 Forbidden.

### 2.5 Atomic Business Mutations, Historical Versioning & DB Immutability

- **Transaction Atomicity:** All **19** state-changing endpoints in `src/Warehouse.Web/Endpoints/MasterDataEndpoints.cs` execute inside explicit EF Core database transactions (`BeginTransactionAsync` / `CommitAsync`):
  - **18 domain master-data mutation handlers** write to both `master_data_audit_logs` (`IAuditLogService.LogChangeAsync`) and `master_data_versions` (`IMasterDataVersionService.RecordVersionAsync`) in the same database transaction. If audit or version writing fails, the transaction rolls back without leaving partial state.
  - **1 platform identity creation handler** (`POST /api/v1/users`, line 40) writes `platform_users` and `platform_identity_audit_logs` (`IPlatformIdentityAuditService.LogUserEventAsync`) atomically in its own transaction.
  - Read-only `POST /api/v1/items/{itemId}/convert` performs quantity math only without database mutation.
- **Concurrency-Safe Monotonic Version Allocation:** `MasterDataVersionService.AcquireEntityLockAsync` acquires a PostgreSQL transaction-scoped advisory lock (`pg_advisory_xact_lock(key1, key2)`) derived deterministically via SHA-256 of `"{entityType}:{entityId}"` (preventing cross-entity blocking while serializing concurrent updates to the same entity). Mutable `PUT`/`DELETE`/reactivation handlers acquire the lock inside the transaction *before* loading the entity and `RecordVersionAsync` re-acquires it before computing `(maxVersion ?? 0) + 1`, preserving both strictly sequential version numbers and unbroken `PreviousStateJson -> NewStateJson` chains without HTTP 500 unique-key collisions.
- **Historical Master-Data Preservation (`MasterDataVersion`):**
  - Captures `EntityType`, `EntityId`, monotonic `VersionNumber`, scope (`OrganizationId`, optional `InventoryOwnerId`, optional `WarehouseId`), `Operation`, `BusinessKey`, `BusinessLabel`, full `PreviousStateJson` (`jsonb`), `NewStateJson` (`jsonb`), `ActorId`, `ActorUsername`, `TimestampUtc`, and `Reason` across entity creations, updates, soft-deactivations, grant/assignment revocations, identifier deletions, and UOM conversion updates. Bin snapshots (`CreateBinSnapshot`) preserve `ZoneCode` alongside `ZoneId` while older snapshots without `ZoneCode` remain readable.
  - Queryable through scoped endpoints: `GET /api/v1/warehouses/{warehouseId}/bins/{binId}/versions`, `GET /api/v1/inventory-owners/{ownerId}/items/{itemId}/versions`, and `GET /api/v1/history/master-data` (supporting optional `entityType`, `entityId`, `warehouseId`, `inventoryOwnerId`, and `asOfUtc` filters, enforcing active warehouse grants for non-admin/non-auditor callers).
- **EF Core + PostgreSQL Append-Only Immutability:**
  - `WarehouseDbContext.SaveChanges` / `SaveChangesAsync` reject any `EntityState.Modified` or `EntityState.Deleted` operation on `MasterDataVersion`, `MasterDataAuditLog`, or `PlatformIdentityAuditLog`.
  - Migration `20261201095352_P01_VersionHistoryAndIdentityAudit` installs PostgreSQL trigger function `prevent_append_only_mutation()` (`BEFORE UPDATE OR DELETE`) on `master_data_versions`, `master_data_audit_logs`, and `platform_identity_audit_logs`.
- **Audit Filtering (`GET /api/v1/audit/master-data`):** Validates warehouse existence (404), active state (403), organization ownership (`WAREHOUSE_ORGANIZATION_MISMATCH` -> 400), and active warehouse grant / role scope.

### 2.6 Tracking Policy & Shelf-Life Guards

- Item create and update validate `ShelfLifeDays >= 0` (rejecting negatives with HTTP 400 Bad Request).
- `LotTrackingPolicy`, `SerialTrackingPolicy`, and `ExpiryTrackingPolicy` default to `"None"` when omitted/null. Closed enum whitelist confirmation remains under open question `WM-OQ-02`.

### 2.7 UOM Conversion, Decimal Precision & Remainder Reporting

Implemented in `src/Warehouse.Web/Services/UomConversionService.cs` and `MasterDataEndpoints.cs`:
- **Factor Validation:** `Multiplier` must be `> 0`, `<= 999999999999.999999`, and have at most **6** decimal places (matching `numeric(18,6)` persistence so sub-micro fractions are rejected at creation/update rather than silently truncated in PostgreSQL). `FromUom` and `ToUom` are trimmed and must differ.
- **Exact Scaled Intermediates & Range Guard:** `CalculateConversion` decomposes `.NET decimal` inputs into exact `BigInteger` `(mantissa, scale)` integers to combine 1-hop and 2-hop (`FromUom -> BaseUom -> ToUom`) ratios without silent 28-digit intermediate `decimal` truncation on large valid `numeric(18,6)` multipliers. Final outputs are normalized to `.NET decimal` scale 6 (`MidpointRounding.AwayFromZero`); results exceeding `.NET decimal` range (~`7.92e28`) return a controlled HTTP `400 Bad Request` rather than overflowing or truncating silently.
- **Explicit Precision/Remainder Contract (`ConvertQuantityResponse`):** Rejects negative quantities (`400 Bad Request`), treats `0` as exact, and returns `ConvertedQuantity`, `PrecisionScale` (`6`), `RoundingMode` (`"Exact"` or `"AwayFromZero"`), `IsExact`, `WasRounded`, `RemainderOrDifference`, and `RemainderUnit` (preferring exact finite decimal representation in source unit, then intermediate base unit for 2-hop, or target-unit delta). For example, `1 EA -> BOX` (`1 BOX = 12 EA`) returns `0.083333 BOX` with `WasRounded = true`, `IsExact = false`, `RemainderOrDifference = 0.000004`, `RemainderUnit = "EA"`.

### 2.8 Facility Assignment & Revocation

- `InventoryOwnerWarehouseAssignment` governs owner-to-warehouse authorization for same-org and cross-org operations, with creation/reactivation (`POST /inventory-owners/{ownerId}/warehouse-assignments`), deactivation (`DELETE /inventory-owners/{ownerId}/warehouse-assignments/{warehouseId}`), and `ScopeAuthorizationService.ValidateWarehouseInventoryOwnerAssignmentAsync`.

---

## 3. Implemented Domain Model & Persistence

Relational schema on PostgreSQL 19 (`warehouse_p01`), managed via EF Core 10 with **5 applied migrations** and **0 pending model changes**:
1. `20261127081616_P01_InitialOrganization`
2. `20261127082031_P01_AddWarehouses`
3. `20261127085520_P01_FacilityAndStockIdentity`
4. `20261201095352_P01_VersionHistoryAndIdentityAudit` (adds `master_data_versions`, `platform_identity_audit_logs`, and `prevent_append_only_mutation()` DB triggers)
5. `20261202085145_P01_PlatformAdminBoundary` (adds `platform_users."IsPlatformAdmin"` `boolean NOT NULL DEFAULT FALSE`)

### Implemented Entities (15 Domain Tables + `__EFMigrationsHistory` = 16 Tables)

*(Note: `Organization` (`organizations`) and `Warehouse` (`warehouses`) remain preserved from the initial P01 migrations with unique `(OperatingOrganizationId, Code)` on `warehouses`.)*

1. **`PlatformUser` (`platform_users`)**:
   - Identity across organizations.
   - Fields: `Id` (UUID PK), `Username` (unique, varchar 100), `DisplayName` (varchar 200), `Email` (varchar 200, nullable), `IsActive` (bool, default `true`), `IsPlatformAdmin` (bool, default `false`, added in `20261202085145_P01_PlatformAdminBoundary`), `CreatedAtUtc` (timestamptz).

2. **`OrganizationMembership` (`organization_memberships`)**:
   - Associates platform users with authorized organizations and assigned roles.
   - Fields: `Id` (UUID PK), `OrganizationId` (FK, Restrict), `UserId` (FK, Restrict), `Role` (varchar 50), `IsActive` (bool, default `true`), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(OrganizationId, UserId)`.

3. **`WarehouseAccessGrant` (`warehouse_access_grants`)**:
   - Enforces explicit facility access grants per user.
   - Fields: `Id` (UUID PK), `WarehouseId` (FK, Restrict), `UserId` (FK, Restrict), `GrantedRole` (varchar 50), `IsActive` (bool, default `true`), `GrantedAtUtc` (timestamptz), `ExpiresAtUtc` (timestamptz, nullable).
   - Constraints: Unique constraint on `(WarehouseId, UserId)`.

4. **`InventoryOwner` (`inventory_owners`)**:
   - Distinguishes warehouse-operating organizations from client/inventory-owning organizations (supporting distributor and future 3PL profiles).
   - Fields: `Id` (UUID PK), `OrganizationId` (FK, Restrict), `Code` (varchar 50), `Name` (varchar 200), `IsActive` (bool, default `true`), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(OrganizationId, Code)`.

5. **`InventoryOwnerWarehouseAssignment` (`inventory_owner_warehouse_assignments`)**:
   - Governs which warehouses an inventory owner's goods may reside in.
   - Fields: `Id` (UUID PK), `InventoryOwnerId` (FK, Restrict), `WarehouseId` (FK, Restrict), `IsActive` (bool, default `true`), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(InventoryOwnerId, WarehouseId)`.

6. **`WarehouseZone` (`warehouse_zones`)**:
   - Functional zones within a warehouse (`Standard`, `Quarantine`, `Pick`, `Bulk`, `Receiving`, `Dispatch`).
   - Fields: `Id` (UUID PK), `WarehouseId` (FK, Restrict), `Code` (varchar 50), `Name` (varchar 200), `ZoneType` (varchar 50), `IsActive` (bool, default `true`), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(WarehouseId, Code)`.

7. **`WarehouseBin` (`warehouse_bins`)**:
   - Storage locations/bins with dimensional, capacity, and status controls.
   - Fields: `Id` (UUID PK), `WarehouseId` (FK, Restrict), `ZoneId` (FK, nullable, Restrict), `Code` (varchar 50), `Aisle` (varchar 50, nullable), `Rack` (varchar 50, nullable), `Shelf` (varchar 50, nullable), `Position` (varchar 50, nullable), `BinType` (varchar 50), `CapacityMaxVolume` (numeric 18,4, nullable), `CapacityMaxWeight` (numeric 18,4, nullable), `IsActive` (bool, default `true`), `IsLocked` (bool, default `false`), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(WarehouseId, Code)`.

8. **`Item` (`items`)**:
   - Ownership-aware item master with stable internal identifier (`Id`) and ownership-scoped SKU uniqueness.
   - Fields: `Id` (UUID PK), `InventoryOwnerId` (FK, Restrict), `Sku` (varchar 100), `Name` (varchar 200), `Description` (varchar 1000, nullable), `BaseUom` (varchar 20), `LotTrackingPolicy` (varchar 50, default `"None"`), `SerialTrackingPolicy` (varchar 50, default `"None"`), `ExpiryTrackingPolicy` (varchar 50, default `"None"`), `ShelfLifeDays` (int, nullable), `IsActive` (bool, default `true`), `CreatedAtUtc` (timestamptz), `UpdatedAtUtc` (timestamptz, nullable).
   - Constraints: Unique constraint on `(InventoryOwnerId, Sku)`. Allows independent owners (e.g., `DA` and `DB`) to share SKU `MAT-1` without collision.

9. **`ItemUomConversion` (`item_uom_conversions`)**:
   - Unit of measure conversion configuration supporting decimal precision (`numeric(18,6)`).
   - Fields: `Id` (UUID PK), `ItemId` (FK, Cascade), `FromUom` (varchar 20), `ToUom` (varchar 20), `Multiplier` (numeric 18,6), `IsActive` (bool, default `true`), `CreatedAtUtc` (timestamptz).
   - Constraints: Unique constraint on `(ItemId, FromUom, ToUom)`.

10. **`ItemIdentifier` (`item_identifiers`)**:
    - Governed barcodes, GTINs, customer codes, and label mappings.
    - Fields: `Id` (UUID PK), `ItemId` (FK, Cascade), `IdentifierType` (varchar 50), `Value` (varchar 100), `Uom` (varchar 20, nullable), `IsActive` (bool, default `true`), `CreatedAtUtc` (timestamptz).
    - Constraints: Unique constraint on `(ItemId, IdentifierType, Value)`.

11. **`MasterDataAuditLog` (`master_data_audit_logs`)**:
    - Append-only audit trail recording actor, action, entity, before/after state diff, and timestamp for all governed master data changes (protected by EF `EnforceAppendOnlyImmutability` and PostgreSQL trigger `trg_master_data_audit_logs_append_only`).
    - Fields: `Id` (UUID PK), `OrganizationId` (UUID), `WarehouseId` (UUID, nullable), `EntityType` (varchar 100), `EntityId` (varchar 100), `Action` (varchar 50), `ActorId` (UUID, nullable), `ActorUsername` (varchar 100), `TimestampUtc` (timestamptz), `ChangeDetailsJson` (text), `Reason` (varchar 500, nullable).
    - Indexes on `(OrganizationId, EntityType, EntityId)` and `TimestampUtc`.

12. **`MasterDataVersion` (`master_data_versions`)**:
    - Append-only historical master-data snapshot store (protected by EF `EnforceAppendOnlyImmutability` and PostgreSQL trigger `trg_master_data_versions_append_only`).
    - Fields: `Id` (UUID PK), `EntityType` (varchar 100), `EntityId` (varchar 100), `VersionNumber` (int), `OrganizationId` (UUID, nullable, FK Restrict), `InventoryOwnerId` (UUID, nullable, FK Restrict), `WarehouseId` (UUID, nullable, FK Restrict), `Operation` (varchar 50), `BusinessKey` (varchar 200, nullable), `BusinessLabel` (varchar 250, nullable), `PreviousStateJson` (jsonb, nullable), `NewStateJson` (jsonb, nullable), `ActorId` (UUID), `ActorUsername` (varchar 100), `TimestampUtc` (timestamptz), `Reason` (varchar 500, nullable).
    - Constraints & Indexes: Unique index on `(EntityType, EntityId, VersionNumber)`; indexes on `(OrganizationId, EntityType, EntityId)`, `InventoryOwnerId`, `WarehouseId`, and `TimestampUtc`.

13. **`PlatformIdentityAuditLog` (`platform_identity_audit_logs`)**:
    - Append-only audit log for platform-level identity administration events (protected by EF `EnforceAppendOnlyImmutability` and PostgreSQL trigger `trg_platform_identity_audit_logs_append_only`).
    - Fields: `Id` (UUID PK), `ActorId` (UUID, FK Restrict), `ActorUsername` (varchar 100), `TargetUserId` (UUID, FK Restrict), `TargetUsername` (varchar 100), `Operation` (varchar 50), `TimestampUtc` (timestamptz), `BeforeStateJson` (jsonb, nullable), `AfterStateJson` (jsonb), `Source` (varchar 100, nullable), `Reason` (varchar 500, nullable).
    - Indexes on `TargetUserId`, `ActorId`, and `TimestampUtc`.

---

## 4. API Endpoints Reference (43 Authenticated `/api/v1` Routes + 3 Public P00 Routes)

| Area | Method & Route | Auth | Purpose |
|---|---|:---:|---|
| **Public P00** | `GET /health/live` | No | Liveness probe (independent of DB) |
| | `GET /health/ready` | No | Readiness probe (verifies PostgreSQL) |
| | `GET /api/v1/platform` | No | Platform metadata (`P01`, `facility-stock-identity`, `0.1.0`) |
| **Users & Identity Audit** | `POST /api/v1/users` | Yes | Create platform user (Admin required; transactional identity audit) |
| | `GET /api/v1/users` | Yes | List platform users scoped to caller's administered orgs |
| | `GET /api/v1/users/{id}` | Yes | Get self or administered org user |
| | `GET /api/v1/audit/identity` | Yes | Query `platform_identity_audit_logs` (Admin-only, tenant-scoped) |
| **Organizations** | `POST /api/v1/organizations` | Yes | Create organization (assigns caller Admin membership) |
| | `GET /api/v1/organizations` | Yes | List organizations for caller |
| | `GET /api/v1/organizations/{id}` | Yes | Get organization details |
| | `POST /api/v1/organizations/{orgId}/memberships` | Yes | Create membership (Admin required, versioned & audited) |
| | `GET /api/v1/organizations/{orgId}/memberships` | Yes | List memberships |
| | `PUT /api/v1/organizations/{orgId}/memberships/{userId}` | Yes | Update membership role/status (Admin required, versioned & audited) |
| **Warehouses & Grants** | `POST /api/v1/organizations/{orgId}/warehouses` | Yes | Create warehouse (versioned & audited) |
| | `GET /api/v1/organizations/{orgId}/warehouses` | Yes | List warehouses in organization scope |
| | `GET /api/v1/warehouses/{id}` | Yes | Get warehouse (explicit active grant required) |
| | `POST /api/v1/warehouses/{warehouseId}/grants` | Yes | Grant warehouse access (versioned & audited) |
| | `GET /api/v1/warehouses/{warehouseId}/grants` | Yes | List warehouse grants |
| | `DELETE /api/v1/warehouses/{warehouseId}/grants/{userId}` | Yes | Revoke warehouse grant (versioned & audited) |
| **Facility Structure** | `POST /api/v1/warehouses/{warehouseId}/zones` | Yes | Create warehouse zone (versioned & audited) |
| | `GET /api/v1/warehouses/{warehouseId}/zones` | Yes | List warehouse zones |
| | `POST /api/v1/warehouses/{warehouseId}/bins` | Yes | Create warehouse bin (versioned & audited) |
| | `GET /api/v1/warehouses/{warehouseId}/bins` | Yes | Query warehouse bins |
| | `GET /api/v1/warehouses/{warehouseId}/bins/{binId}` | Yes | Get bin details |
| | `PUT /api/v1/warehouses/{warehouseId}/bins/{binId}` | Yes | Update bin / lock / attributes (versioned & audited) |
| | `GET /api/v1/warehouses/{warehouseId}/bins/{binId}/versions` | Yes | Read historical versions for a bin |
| **Inventory Owners** | `POST /api/v1/organizations/{orgId}/inventory-owners` | Yes | Create inventory owner (versioned & audited) |
| | `GET /api/v1/organizations/{orgId}/inventory-owners` | Yes | List inventory owners |
| | `GET /api/v1/inventory-owners/{id}` | Yes | Get inventory owner |
| | `POST /api/v1/inventory-owners/{ownerId}/warehouse-assignments` | Yes | Assign/reactivate owner-warehouse link (versioned & audited) |
| | `DELETE /api/v1/inventory-owners/{ownerId}/warehouse-assignments/{warehouseId}` | Yes | Deactivate owner-warehouse assignment (versioned & audited) |
| | `GET /api/v1/inventory-owners/{ownerId}/warehouse-assignments` | Yes | List warehouse assignments |
| **Item Master** | `POST /api/v1/inventory-owners/{ownerId}/items` | Yes | Create item (Operator+ required; versioned & audited) |
| | `GET /api/v1/inventory-owners/{ownerId}/items` | Yes | List items (scoped, paged) |
| | `GET /api/v1/inventory-owners/{ownerId}/items/{itemId}` | Yes | Get item details |
| | `PUT /api/v1/inventory-owners/{ownerId}/items/{itemId}` | Yes | Update item (Operator+ required; versioned & audited) |
| | `GET /api/v1/inventory-owners/{ownerId}/items/{itemId}/versions` | Yes | Read historical versions for an item |
| **UOM Conversions** | `POST /api/v1/items/{itemId}/conversions` | Yes | Add UOM conversion (Operator+ required; max 6dp; versioned & audited) |
| | `PUT /api/v1/items/{itemId}/conversions/{conversionId}` | Yes | Update UOM conversion factor/status (Operator+ required; versioned & audited) |
| | `GET /api/v1/items/{itemId}/conversions` | Yes | List item conversions |
| | `POST /api/v1/items/{itemId}/convert` | Yes | Convert quantity (rejects negative qty; returns remainder/rounding metadata) |
| **Identifiers** | `POST /api/v1/items/{itemId}/identifiers` | Yes | Add identifier (Operator+ required; versioned & audited) |
| | `GET /api/v1/items/{itemId}/identifiers` | Yes | List identifiers |
| | `DELETE /api/v1/items/{itemId}/identifiers/{identifierId}` | Yes | Delete identifier (Operator+ required; versioned & audited) |
| **Audit & History** | `GET /api/v1/audit/master-data` | Yes | Query `master_data_audit_logs` (tenant & warehouse-grant scoped) |
| | `GET /api/v1/history/master-data` | Yes | Query `master_data_versions` (supports `asOfUtc`, entity/scope filters) |

---

## 5. Unresolved Business Decisions & Remaining Limitations

The following items are explicitly documented as **provisional decisions or unresolved operational boundaries awaiting mentor/product confirmation**:

1. **WM-OQ-02 Tracking Policy Vocabulary (PROVISIONAL):**
   - The authoritative Product Bible (Set 01 § 3) identifies tracking policy value vocabulary as open question `WM-OQ-02`.
   - Current implementation defaults `LotTrackingPolicy`, `SerialTrackingPolicy`, and `ExpiryTrackingPolicy` to `"None"` and stores string values (max 50 chars), while strictly rejecting negative `ShelfLifeDays`.
   - The formal closed enum vocabulary (e.g. `None`, `Optional`, `Mandatory`) is not yet codified by product owners and remains provisional.
2. **WM-OQ-02 Downstream UOM Remainder Allocation Rules (PROVISIONAL):**
   - P01 conversion calculations use exact `BigInteger` intermediates, normalize to scale 6 (`MidpointRounding.AwayFromZero`), and explicitly report `IsExact`, `WasRounded`, `PrecisionScale`, `RoundingMode`, `RemainderOrDifference`, and `RemainderUnit` without silent precision loss.
   - How downstream P02+ receiving/picking workflows split, round, or book fractional remainder units remains subject to product/mentor confirmation under `WM-OQ-02`.
3. **WM-OQ-01 Detailed Cross-Organization 3PL Workflows (PROVISIONAL):**
   - Data entities (`InventoryOwnerWarehouseAssignment`) and scope authorization helpers (`ValidateWarehouseInventoryOwnerAssignmentAsync`) exist and are verified by automated tests.
   - Detailed multi-facility, cross-organization 3PL consignment and client onboarding workflows remain provisional pending business operations approval.
4. **Production Authentication Scheme:**
   - Production environment fails closed via `FailClosedAuthenticationHandler` (returning HTTP 401 Unauthorized for all protected endpoints).
   - Integration with an external Identity Provider (JWT Bearer, OAuth2/OIDC, or corporate SSO) is required prior to production deployment.
5. **Role Catalogue & Granular Permissions:**
   - Roles currently supported: `Administrator`, `WarehouseAdmin`, `InventoryManager`, `Operator`, `Auditor`, `Viewer` (alongside `PlatformUser.IsPlatformAdmin` for global platform user creation).
   - Granular claim-based capability permissions vs coarse role strings remain subject to future phase governance.
6. **Active Tenant Selection:**
   - Multi-tenant users currently select target organizations via route/query parameters. A global tenant context header or claim-based session token remains to be finalized.
7. **Warehouse Grant Expiry Lifecycle:**
   - Expiration dates (`ExpiresAtUtc`) are checked dynamically on access, but automated expiration notifications or background revocation jobs remain unconfigured.
8. **Site-level Overrides:**
   - Item tracking policies (lot/serial/expiry) are defined at the item master level. Facility-specific overrides are deferred until warehouse-level override authorization rules are approved.

---

## 6. Verification Evidence

### 6.1 Automated Test Suite Results (Current 103-Test Suite & 86-Test Baseline Breakdown)
- **Current Post-Corrections Command:** `dotnet test Warehouse.slnx -c Release --no-build --logger "console;verbosity=minimal"`
- **Current Result:** **Total tests: 103 | Passed: 103 | Failed: 0 | Skipped: 0** (`6–7 s`, verified against live PostgreSQL `warehouse_p01`)
- **Test Suite Files & Method Distribution:**
  - `tests/Warehouse.Tests/P01FacilityAndStockIdentityTests.cs`: **50** test methods (Baseline Categories 1–12)
  - `tests/Warehouse.Tests/P01AdditionalTests.cs`: **36** test methods (Baseline Categories 13–18)
  - `tests/Warehouse.Tests/P01CorrectionsTests.cs`: **17** test methods (Correction Categories 19–25)
  - `tests/Warehouse.Tests/TestAuthHandler.cs`: Test authentication infrastructure helper (isolated in `Warehouse.Tests`)

- **Historical 86-Test Baseline Categories (Preserved & Re-Verified in Current 103-Test Run):**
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
  11. **User Management Authorization (5 tests):** Ordinary users cannot enumerate users (403); ordinary users cannot create users (403); authorized Administrators (`IsPlatformAdmin = true` in the updated privilege model) can create and list users; ordinary users can retrieve their own profile (200 OK); cross-organization user lookups are rejected (403).
  12. **Role Validation and Preconditions (5 tests):** Membership rejects inactive target users (400); membership rejects invalid roles (400); warehouse grant rejects inactive target users (400); warehouse grant rejects target users lacking organization membership (400); warehouse grant rejects invalid roles (400).
  13. **Inventory Owner Warehouse Assignments (9 tests):** Same-org assignment works; cross-org without assignment denied; cross-org with active assignment allowed; inactive assignments listed; inactive assignment reactivation; unauthorized operator assignment denied; duplicate active assignment rejected (409 Conflict); unauthorized user reading assignments denied (403); unauthorized user reactivating assignment denied (403).
  14. **Tracking Policy & Shelf-Life Validation (3 tests):** Negative shelf-life rejected on item create (400); negative shelf-life rejected on item update (400); zero shelf-life accepted.
  15. **UOM Conversion Precision & Guardrails (9 tests):** Identity conversion; direct conversion integer multiplication without rounding; inverse conversion round-trip documented; fractional inverse precision rounding and remainder documented; inactive conversion ignored; missing conversion path returns 400; non-positive multiplier rejected (400); same-unit conversion rejected (400); duplicate conversion with padded whitespace rejected (409 Conflict).
  16. **SKU Uniqueness & Partitioning (5 tests):** Same SKU across different inventory owners allowed; duplicate SKU within same owner rejected (409); cross-owner item retrieval forbidden (404/403); database unique index enforces uniqueness at PostgreSQL engine level; duplicate SKU with padded whitespace rejected (409 Conflict).
  17. **Persistence Integrity & Change Capture (2 tests):** Explicit EF Core transactions commit business entity and audit log atomically; item update audit capture records complete before and after state diff.
  18. **Direct Scope Authorization Helper Tests (8 tests):** `ValidateWarehouseInventoryOwnerAssignmentAsync` verified for same-org inherent access, cross-org with active assignment, cross-org unassigned 403, inactive warehouse 403, inactive owner 403, inactive assignment 403, non-existent warehouse 404, and non-existent owner 404.

- **P01 Correction & Hardening Categories (`P01CorrectionsTests.cs`, 17 tests):**
  19. **`HistoricalMasterDataPreservationTests` (6 tests):** Item/bin/membership/grant/assignment/identifier/conversion version snapshots (including `ZoneCode` in bin snapshots), scoped history retrieval denials, atomic rollback on failure, and EF + PostgreSQL trigger immutability.
  20. **`UomRemainderAndPrecisionTests` (3 tests):** Exact/zero conversions, repeating decimal round-trip remainder reporting (`RemainderOrDifference`, `RemainderUnit`), negative quantity rejection, and `>6dp` factor rejection.
  21. **`PlatformIdentityAuditTests` (2 tests):** Atomic `platform_identity_audit_logs` capture without secrets, tenant-scoped `GET /audit/identity` access, and rollback on failure.
  22. **`P01EndpointCoverageTests` (1 test):** Bin read/list endpoints, non-admin warehouse filtering, and `Viewer` write denials.
  23. **`PlatformAdminPrivilegeSeparationTests` (1 test):** Proves `Viewer`, `Operator`, and org-only `Administrator` cannot obtain global user-creation privileges by creating an organization; `IsPlatformAdmin` is required.
  24. **`VersionConcurrencyTests` (1 test):** 6 parallel same-entity `PUT /items` updates produce strictly sequential versions `1..7` with zero HTTP 500s and unbroken state chains, while independent entities update concurrently.
  25. **`RoleNormalizationAndHierarchyTests` & `ExtendedRoleMatrixAndUomBoundaryTests` (3 tests):** Case-insensitive & canonical role semantics across `POST /users`, `GET /users`, `GET /users/{id}`, and `GET /audit/identity`; full `Auditor` & `Viewer` negative HTTP write matrix; `Operator`/`InventoryManager`/`WarehouseAdmin` permissions; 2-hop large `numeric(18,6)` `BigInteger` precision and overflow `400` handling.

### 6.2 Core Evidence Index (CHK-01 .. CHK-15 + Mentor Correction Proofs)

| Check ID | Area | Test Method | Expected | Observed | File & Line |
|---|---|---|---|---|---|
| **CHK-01** | Multi-Tenant Org Boundary | `Auth17_Cross_Organization_Access_Denied` | 403 Forbidden | 403 Forbidden | `P01FacilityAndStockIdentityTests.cs:955` |
| **CHK-02** | Warehouse Facility Boundary | `Auth18_Unauthorized_Warehouse_Access_Denied` | 403 Forbidden | 403 Forbidden | `P01FacilityAndStockIdentityTests.cs:966` |
| **CHK-03** | Expired Warehouse Grant | `Auth19_Expired_Warehouse_Grant_Is_Denied` | 403 Forbidden | 403 Forbidden | `P01FacilityAndStockIdentityTests.cs:978` |
| **CHK-04** | Inventory Owner Boundary | `Auth21_Inventory_Owner_Boundary_Enforced` | 403 Forbidden | 403 Forbidden | `P01FacilityAndStockIdentityTests.cs:1028` |
| **CHK-05** | Shared SKU Across Owners | `Sku_Same_Sku_Under_Different_Owners_Permitted` | 201 Created | 201 Created | `P01AdditionalTests.cs:922` |
| **CHK-06** | Duplicate SKU Within Owner | `Sku_Duplicate_Within_Same_Owner_Rejected` | 409 Conflict | 409 Conflict | `P01AdditionalTests.cs:968` |
| **CHK-07** | Non-Negative Shelf Life | `TrackingPolicy_Negative_ShelfLife_On_Create_Rejected` | 400 Bad Request | 400 Bad Request | `P01AdditionalTests.cs:482` |
| **CHK-08** | Positive UOM Multiplier | `Uom_Zero_Multiplier_Rejected_At_Creation` | 400 Bad Request | 400 Bad Request | `P01AdditionalTests.cs:773` |
| **CHK-09** | Same-Unit UOM Guard | `Uom_SameUnit_Conversion_Rejected_At_Creation` | 400 Bad Request | 400 Bad Request | `P01AdditionalTests.cs:818` |
| **CHK-10** | Transactional Audit Rollback | `Atomic_Business_Mutation_Rolls_Back_When_Audit_Fails` | 500 & Rollback | 500 & Rollback | `P01FacilityAndStockIdentityTests.cs:1349` |
| **CHK-11** | Audit Actor Tamper Guard | `Auth24_Client_Cannot_Forge_Audit_Actor` | 201 (Actor Pinned) | 201 (Actor Pinned) | `P01FacilityAndStockIdentityTests.cs:1122` |
| **CHK-12** | Impersonation Header Block | `Auth3_XUserId_Header_Cannot_Impersonate` | 401 Unauthorized | 401 Unauthorized | `P01FacilityAndStockIdentityTests.cs:507` |
| **CHK-13** | Production Fail-Closed | `Auth8_9_Production_Protected_Endpoints_Return_401` | 401 Unauthorized | 401 Unauthorized | `P01FacilityAndStockIdentityTests.cs:863` |
| **CHK-14** | P00 Health & P01 Metadata | `Check11_P00_Endpoints_Still_Work` | 200 (Live/Ready/P01) | 200 (Live/Ready/P01) | `P01FacilityAndStockIdentityTests.cs:104` |
| **CHK-15** | Stock-on-Hand Absence | `Check12_No_Stock_On_Hand_Exists_In_P01` | Tables Absent | Tables Absent | `P01FacilityAndStockIdentityTests.cs:127` |
| **COR-A1** | Item History & Labels Preserved | `History_Item_Update_Preserves_Previous_Label_Policies_And_Owner_Scope` | v1/v2 Snapshots | 200 & JSONB Verified | `P01CorrectionsTests.cs:73` |
| **COR-A2** | Bin History & Attributes Preserved | `History_Bin_Update_Preserves_Previous_Label_Attributes_And_Warehouse_Scope` | v1/v2 Snapshots | 200 & JSONB Verified | `P01CorrectionsTests.cs:146` |
| **COR-A3** | Membership/Grant/Assign/Conv/Id History | `History_Membership_Grant_Assignment_Identifier_And_Conversion_Changes_Preserve_Previous_State` | Versioned States | Verified | `P01CorrectionsTests.cs:195` |
| **COR-A4** | History Scope & Atomic Rollback | `History_Unauthorized_Users_Cannot_Read_Other_Org_Or_Warehouse_History` / `History_Failed_Mutation_Leaves_No_Orphaned_History_And_Failed_History_Rolls_Back_Mutation` | 403 / Full Rollback | 403 / Zero Orphans | `P01CorrectionsTests.cs:323, 366` |
| **COR-A5** | EF & PostgreSQL Trigger Immutability | `History_And_Audit_Records_Are_Immutable_At_EF_And_PostgreSQL_Levels` | Update/Delete Blocked | EF + PG 23000/P0001 Blocked | `P01CorrectionsTests.cs:408` |
| **COR-B1** | Exact & Repeating UOM Remainder | `Uom_Exact_And_Zero_Conversions_Report_Exact_Without_Rounding` / `Uom_Repeating_Decimal_And_RoundTrip_Report_Rounding_And_Exact_Loss` | Exact & Loss Visible | `RemainderOrDifference` Verified | `P01CorrectionsTests.cs:473, 497` |
| **COR-B2** | Negative Qty & >6dp Multiplier Guard | `Uom_Negative_Quantity_And_Invalid_Or_Excessive_Precision_Factors_Rejected` | 400 Bad Request | 400 Bad Request | `P01CorrectionsTests.cs:525` |
| **COR-C1** | Atomic User Identity Audit & Scope | `IdentityAudit_User_Creation_Records_Atomic_Audit_Without_Secrets_And_Blocks_Unauthorized_Access` / `IdentityAudit_Failed_User_Creation_Or_Failed_Audit_Leaves_No_Partial_State` | 201 + Scoped Log / Rollback | Verified | `P01CorrectionsTests.cs:595, 657` |
| **COR-D1** | List Endpoints & Viewer Restrictions | `V01_Bin_Reads_List_Endpoints_And_Role_Restrictions_Are_Enforced` | Read 200 / Viewer Write 403 | Verified | `P01CorrectionsTests.cs:716` |
| **COR-E1** | Platform Admin Privilege Separation | `PlatformAdminPrivilegeSeparationTests.OrgCreation_Does_Not_Grant_Viewer_Operator_Or_OrgAdmin_Global_User_Creation_Rights` | Org-only Admin/Op/Viewer 403 on `POST /users`; PlatformAdmin 201 | Verified | `P01CorrectionsTests.cs:816` |
| **COR-E2** | Concurrent Same-Entity Version Allocation | `VersionConcurrencyTests.History_Concurrent_Updates_To_Same_Entity_Produce_Sequential_Versions_Without_500_And_Independent_Entities_Proceed` | Sequential `1..7`, 0 HTTP 500s, Independent B OK | Verified | `P01CorrectionsTests.cs:892` |
| **COR-E3** | Case-Insensitive & Canonical Role Semantics | `RoleNormalizationAndHierarchyTests.RoleNormalization_Differently_Cased_Administrator_Works_On_User_And_Audit_Endpoints_Without_Escalation` | Canonical writes; case-insensitive reads; no escalation | Verified | `P01CorrectionsTests.cs:977` |
| **COR-E4** | Auditor & Viewer Negative Write Matrix | `ExtendedRoleMatrixAndUomBoundaryTests.V01_Auditor_And_Viewer_Negative_Write_Matrix_And_Legitimate_Operator_Roles_Enforced` | Auditor & Viewer 403 on writes; Op/Mgr/WhAdmin OK | Verified | `P01CorrectionsTests.cs:1086` |
| **COR-E5** | Two-Hop Large UOM & Overflow Guard | `ExtendedRoleMatrixAndUomBoundaryTests.Uom_TwoHop_And_Large_Numeric18Scale6_Precision_And_Overflow_Handled_Safely` | Exact `BigInteger` intermediates; 400 on overflow | Verified | `P01CorrectionsTests.cs:1176` |

### 6.3 Multi-Tenant Fixture Verification

Four fixture groups exercise P01 multi-tenant, facility, inventory-owner, concurrency, and role-hierarchy isolation controls:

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

**Fixture B — Scope Security Tests (`SeedBaseScenarioAsync`, lines 916–952, and isolated tests in `ScopeSecurityTests`, `P01FacilityAndStockIdentityTests.cs`):**
- **Base Scenario (`SeedBaseScenarioAsync`):** Organizations `ORG-D-{guid}` (`admin`) and `ORG-F-{guid}` (`foreign`); one warehouse `WH-{guid}` under `ORG-D-{guid}`; `clerk` (Operator member in `ORG-D-{guid}` without a warehouse grant).
- **CHK-01 (`Auth17`):** `foreignClient` denied access to `ORG-D-{guid}` (HTTP 403 Forbidden).
- **CHK-02 (`Auth18`):** `clerkClient` (no warehouse grant) denied access to `WH-{guid}` (HTTP 403 Forbidden).
- **CHK-03 (`Auth19`):** Uses a dedicated fixture (`Org_Exp_{guid}`, `WH-EXP-{guid}`) with an already-expired `ExpiresAtUtc` grant; access returns HTTP 403 Forbidden.
- **CHK-04 (`Auth21`):** Creates owner `OWNER-DA` and item `SKU-21` under `ORG-D-{guid}`; `foreignClient` denied reading `OWNER-DA`'s item (HTTP 403 Forbidden).

**Fixture C — SKU Partitioning & Cross-Org Owner Assignment (`P01AdditionalTests.cs`):**
- **CHK-05 (`Sku_Same_Sku_Under_Different_Owners_Permitted`, lines 922–962):** Uses `orgA` (`SkuOrgA_{guid}`) / `ownerA` (`Owner A`, code `OA-{6}`) and `orgB` (`SkuOrgB_{guid}`) / `ownerB` (`Owner B`, code `OB-{6}`); both create SKU `MAT-SHARED` (HTTP 201 Created) with distinct `Item.Id` values.
- **CHK-06 (`Sku_Duplicate_Within_Same_Owner_Rejected`, lines 968–994):** Uses `org` (`SkuDupOrg_{guid}`) / `owner` (`Dup Owner`, code `DUP-{6}`); first `MAT-DUP` returns HTTP 201 Created, duplicate `MAT-DUP` returns HTTP 409 Conflict.
- **Cross-Owner Read & Cross-Org Assignment Isolation (`Sku_Cross_Owner_Item_Read_Denied`, lines 1033–1065; `InventoryOwnerWarehouseAssignmentTests`, lines 84–177):** Exercises `orgA`/`ownerA` vs `orgB`/`ownerB` (HTTP 403 Forbidden on cross-owner item read and unassigned cross-org warehouse assignment).

**Fixture D — P01 Corrections, Privilege Separation, Concurrency & Role Matrix (`P01CorrectionsTests.cs`):**
- Exercises multi-org (`OrgA`/`OrgB`) history isolation, concurrent `PUT` updates on `Item` (`CONC-A`, `CONC-B`), `IsPlatformAdmin` vs self-service org creation (`Viewer`, `Operator`, org-only `Administrator`), mixed-case roles (`"administrator"`, `"ADMINISTRATOR"`, `"oPeRaToR"`, `"viewer"`), and full `Auditor`/`Viewer`/`Operator`/`InventoryManager`/`WarehouseAdmin` endpoint role matrices.

### 6.4 Database, Smoke Test, Export Reconciliation & Asset Verification
- **EF Core Migrations & Model State:** All 5 migrations applied in `__EFMigrationsHistory`; `dotnet ef migrations has-pending-model-changes --configuration Release --no-build` reported `"No changes have been made to the model since the last migration."`
- **PostgreSQL Schema Readback:** Verified `platform_users."IsPlatformAdmin"` (`boolean`, default `false`), 16 tables in `public`, `item_uom_conversions."Multiplier"` as `numeric(18,6)`, `jsonb` snapshot columns, 3 active `BEFORE UPDATE OR DELETE` append-only triggers calling `prevent_append_only_mutation`, and intact persisted rows (`orgs = 2010`, `users = 683`, `versions = 1169`, `id_audits = 17`).
- **P01/V01 Export Reconciliation:** Standalone operational report/statement exports belong to P09 (`WM-BR-25` / `P09/V11`), P07 logistics manifest handoff (`WM-BR-19` / `P07/V08`), and P10 client export revocation (`WM-BR-28` / `P10/V14`). In P01, scoped JSON list, audit, and version-history retrieval endpoints enforce tenant/owner/warehouse/role boundaries; standalone file export is marked `NOT_APPLICABLE` for P01.
- **Published Release Smoke Checks (`dotnet publish -c Release` + `scripts/smoke.py`):**
  - `python -B scripts/smoke.py http://127.0.0.1:5080` -> `PASS: liveness, platform metadata, UI and assets, warehouse receipt route returns 404` (exit `0`)
  - `python -B scripts/smoke.py http://127.0.0.1:5080 --phase P01` -> `PASS: liveness, platform metadata, UI and assets, warehouse receipt route returns 404` (exit `0`)
  - Verified `/health/live`, `/health/ready`, `/api/v1/platform`, static UI assets (`node --check src/Warehouse.Web/wwwroot/platform.js` exit `0`), 404 on `/api/v1/receipts`, and fail-closed 401 on `/api/v1/users`, `/api/v1/audit/identity`, `/api/v1/history/master-data`.

### 6.5 Repomix Snapshot Provenance & Historical Audit Artifacts

- **Repomix Tool Version:** `1.19.0` (verified via `npx repomix --version`)
- **Submitted Committed-Source Snapshot (`9d3ed4a`):**
  - **File:** `repomix-p01-committed-9d3ed4a.md` (`C:\Users\mahes\Desktop\warehouse anti\Warehouse_Phase_0_dotNET_v0.1.0\repomix-p01-committed-9d3ed4a.md`)
  - **Git Archive Provenance:** Generated from a clean `git archive` export of commit `9d3ed4adf7932a5921c897473b4e88d57157be2d`, containing the P01 implementation and documented acceptance evidence. In a subsequent Git verification, both local `master` and remote `origin/master` were confirmed to point to this commit.
  - **SHA-256 Hash Verification:** `1F994C129C921F0C20C429545DC35E6FEB79110F6E970D8667ABFA5EABC59AA3` (the submitted snapshot file's SHA-256 hash was independently calculated and matched this recorded hash; hash verification confirms file integrity separately from the Git archive provenance above).

#### Historical Pre-Correction Snapshots (Preserved from Prior Baseline `f72691fe4b2e557ce45e09b6d60ec7272426597`)
- **Historical Committed Snapshot (`a3f1108`):**
  - **Path:** `C:\Users\mahes\.gemini\antigravity\brain\f868d25a-9a46-4e86-82db-d26f0be9b63f\scratch\repomix-head-commit-snapshot.md`
  - **Scope:** Generated from a clean `git archive HEAD` export at commit `a3f1108ddba76f534c423be81e626c83393533da` (51 tracked files; excludes `.git`, `bin/`, `obj/`, untracked audit artifacts; contains the unpatched committed `scripts/smoke.py`).
  - **SHA-256 Hash:** `BAC6EAB9C75A346BEA4FB1E9859FE855A7DEF73A8A602E0A5A0916C096517D19`
- **Historical Working-Tree Snapshot (`repomix-p01-head-snapshot.md`):**
  - **Path:** `c:\Users\mahes\Desktop\warehouse anti\Warehouse_Phase_0_dotNET_v0.1.0\repomix-p01-head-snapshot.md`
  - **Scope:** Generated from the pre-correction working tree (51 tracked files; excludes `P01-SHA256.txt`, `test-failures.txt`, `repomix-output.md`, `bin/**`, `obj/**`, `artifacts/**`; includes the modified `scripts/smoke.py`). Despite `-head-` in the filename, its contents reflect that earlier working tree rather than committed `a3f1108`.
  - **SHA-256 Hash:** `E96159C79C7926269E0106DFC9768635C191090E190671E372E9BB2306BA1BC8`
- **Historical Earlier Tracked Snapshot (`repomix-p01-sanitized.md`):**
  - **Path:** `c:\Users\mahes\Desktop\warehouse anti\Warehouse_Phase_0_dotNET_v0.1.0\repomix-p01-sanitized.md`
  - **Scope:** 51 tracked files with unpatched `scripts/smoke.py`.
  - **SHA-256 Hash:** `DE63E397EB1E1A2434255E77428D4AF2CD16CAE8793912051B21F19DCA042D62`
- **Historical Baseline Artifact (`P01-SHA256.txt` & `repomix-output.md`):**
  - **Recorded Hash in `P01-SHA256.txt`:** `648624619FFD7A9878AD0DC1E1E1D6B38737982D7A5CE270352E65AE4D1D1E16`
  - **Provenance:** Matches `c:\Users\mahes\Desktop\warehouse anti\Warehouse_Phase_0_dotNET_v0.1.0\Warehouse_Phase_0\repomix-output.md`. Preserved untouched alongside `test-failures.txt`.

---

## 7. Review Readiness Declaration

- **P01 Implementation Commit:** `9d3ed4adf7932a5921c897473b4e88d57157be2d` (local `master` and remote `origin/master` verified to point to this exact commit).
- **Status:** The P01 implementation and acceptance evidence (`103 passed, 0 failed, 0 skipped`, 5 applied EF Core migrations with 0 pending model changes, negative authorization, concurrent-update, append-only history, and UOM boundary tests, PostgreSQL immutability triggers, and Release smoke checks) are committed and pushed, and the submitted Repomix snapshot (`repomix-p01-committed-9d3ed4a.md`, SHA-256 `1F994C129C921F0C20C429545DC35E6FEB79110F6E970D8667ABFA5EABC59AA3`) hash has been independently verified.
- **Known Retained Limitations:** Production JWT/OIDC identity-provider integration has not been implemented (Production fails closed with HTTP 401); fresh empty-database migration installation was not independently verified; Docker container runtime verification was not performed; `WM-OQ-01` and `WM-OQ-02` remain unresolved policy questions; existing historical bin snapshots created before the `ZoneCode` correction may not contain `ZoneCode`.
- **Closure Disposition:** **READY FOR FINAL MENTOR EVIDENCE REVIEW AND FORMAL CLOSURE** (mentor closure and P02 authorization remain pending formal mentor approval).
