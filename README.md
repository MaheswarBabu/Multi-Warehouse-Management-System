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

## Handoff

P01 establishes the identity and master-data foundation for later warehouse execution phases. It includes organization membership, warehouse access grants, inventory-owner assignments, warehouse zones and bins, ownership-aware item records, UOM conversions, item identifiers, tracking-policy fields, and audit records.

The implementation uses decimal arithmetic for quantity conversions and transactional handling for master-data changes. Detailed tracking-policy vocabulary, UOM rounding and remainder handling, and cross-organization 3PL workflows remain configurable or subject to future business-rule definition under WM-OQ-01 and WM-OQ-02.

P00 provides the engineering foundation. P01 extends it with facility, identity, ownership, and stock master-data capabilities.

## Verification record

| Check | Result |
|---|---|
| .NET 10 Release build | Passed |
| Automated tests | Passed — 86 total, 0 failed, 0 skipped |
| Application smoke test | Passed |
| EF Core pending model changes check | Passed — no pending model changes |
| Git staged whitespace check | Passed |
| Repomix security pattern scan | Passed — zero matches across five checked patterns |