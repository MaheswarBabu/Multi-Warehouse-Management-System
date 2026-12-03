# Multi-Warehouse Management & Distribution Execution · P01

Version 0.1.0 · Facility and stock identity foundation

The ASP.NET Core 10 application provides the initial business foundation for multi-warehouse operations. P01 introduces organization and tenant identity, user memberships, role-based authorization, warehouse access grants, inventory ownership, warehouse and facility master data, item management, unit-of-measure conversions, and master-data audit logging.

The initial target profile is a regional distributor, with multi-owner 3PL operations as a future profile. The implementation establishes organization, warehouse, and inventory-owner access boundaries. Development authentication uses a server-configured test identity, while protected production endpoints fail closed when authentication is not configured. External enterprise identity-provider integration is not included in this phase.

## Run and verify

Install .NET SDK 10.0.404 or a compatible newer .NET 10 SDK. Configure the PostgreSQL connection through the supported configuration or User Secrets. Do not commit credentials.

From the repository root, run:

```sh
dotnet restore Warehouse.slnx
dotnet build Warehouse.slnx -c Release
dotnet test Warehouse.slnx -c Release --logger "console;verbosity=minimal"
```

To start the application in the development environment:

```powershell
$env:ASPNETCORE_ENVIRONMENT = "Development"
$env:DOTNET_ENVIRONMENT = "Development"
dotnet run --project src/Warehouse.Web/Warehouse.Web.csproj --urls http://127.0.0.1:5080
```

Open http://127.0.0.1:5080. The application exposes process liveness at `GET /health/live`, readiness at `GET /health/ready`, and product metadata at `GET /api/v1/platform`. Run `python scripts/smoke.py http://127.0.0.1:5080` from the repository root to verify the application.

For database migration verification, run:

```sh
dotnet ef migrations has-pending-model-changes --project src/Warehouse.Web/Warehouse.Web.csproj
```

## Offline Platform Administrator Bootstrap and Recovery

No public HTTP bootstrap endpoint exists. Self-service `POST /api/v1/organizations` grants `Administrator` membership only for the newly created organization and never grants `PlatformUser.IsPlatformAdmin`. Global user creation (`POST /api/v1/users`) requires `IsPlatformAdmin = true`.

Initial provisioning and last-administrator recovery are **operational procedures requiring privileged PostgreSQL database access** by an authorized database operator (do not commit credentials or connection strings):

1. On a fresh empty database where no user exists yet, insert the initial active user row first inside a transaction, or select an existing active user in `platform_users`.
2. Promote the verified user inside a parameterized, transaction-safe `psql` session:

```sql
-- Connect as a privileged database operator:
-- psql -h <host> -p <port> -U <privileged_db_operator> -d <database> -v target_username='initial_platform_admin'
BEGIN;

-- Verify the target user exists and is active (abort with ROLLBACK if 0 rows or inactive)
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

3. **Verify:** Run `SELECT "Id", "Username", "IsActive", "IsPlatformAdmin" FROM platform_users WHERE "IsPlatformAdmin" = TRUE;` and confirm `POST /api/v1/users` succeeds (`201 Created`) for that authenticated user.
4. **Last-Admin Recovery:** If the last platform administrator becomes unavailable, repeat the privileged `BEGIN; ... COMMIT;` procedure for an active replacement user and, if needed, deactivate/demote the unavailable account (`"IsActive" = FALSE, "IsPlatformAdmin" = FALSE`) in the same transaction.

## Handoff

P01 establishes the identity and master-data foundation for later warehouse execution phases. It includes organization membership, warehouse access grants, inventory-owner assignments, warehouse zones and bins, ownership-aware item records, UOM conversions, item identifiers, tracking-policy fields, and audit records.

The implementation uses decimal arithmetic for quantity conversions and transactional handling for master-data changes. Detailed tracking-policy vocabulary, UOM rounding and remainder handling, and cross-organization 3PL workflows remain configurable or subject to future business-rule definition under WM-OQ-01 and WM-OQ-02.

P00 provides the engineering foundation. P01 extends it with facility, identity, ownership, and stock master-data capabilities.

## Verification record

| Check | Result |
|---|---|
| .NET 10 Release build | Passed |
| Automated tests | Passed — 103 total, 0 failed, 0 skipped |
| Application smoke test | Passed (auto-detect & `--phase P01`) |
| EF Core pending model changes check | Passed — no pending model changes |
| JS syntax check (`platform.js`) | Passed |
| PostgreSQL triggers & schema readback | Passed — 5 migrations, 16 tables, 3 append-only triggers |