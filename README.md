# Multi-Warehouse Management & Distribution Execution · P00

Version 0.1.0 · Engineering foundation for review

The ASP.NET Core 10 host provides a system status page, process liveness at `GET /health/live` and product metadata at `GET /api/v1/platform`. Business APIs and persistence begin in later phases. The proposed first profile is a regional distributor, with a multi-owner 3PL as the second profile. This foundation reuses the established portfolio host pattern. It requires no customer data, credentials or external connections.

## Run and verify

Install .NET SDK 10.0.404 or a compatible newer .NET 10 feature band. From the extracted root:

```sh
dotnet build Warehouse.slnx -c Release
dotnet run --project src/Warehouse.Web -c Release -- --urls http://127.0.0.1:5080
```

Open http://127.0.0.1:5080. In a second terminal run `python3 scripts/smoke.py` from the source root. It checks liveness, identity, assets and the expected 404 on the future warehouse receipt route.

For publish verification run `dotnet publish src/Warehouse.Web -c Release --no-build -o artifacts/publish`, start `dotnet Warehouse.Web.dll --urls http://127.0.0.1:5080` from the publish directory, and repeat smoke from the source root. For container verification run `docker build -t warehouse-execution:p00 .` and `docker run --rm -p 127.0.0.1:5080:8080 warehouse-execution:p00` and repeat the same smoke.

## Handoff

Review the exact archive source and repository commit. Produce fresh source evidence before P01. Companion Sets 01–05 define receiving, quarantine, put-away, bin movement, counts, order allocation, pick/pack, shipment handoff and inter-warehouse custody. The WMS owns physical execution and location evidence within the warehouse. ERP owns commercial inventory and accounting. Logistics takes over released shipments at an agreed custody boundary.

## Verification record

| Check | Result |
|---|---|
| SDK 10.0.404, Release build | Passed with zero warnings and errors |
| Release publish and startup from output | Passed |
| HTTP smoke against published host | Passed |
| JavaScript syntax | Passed |
| Browser visual/accessibility | Passed. Browser UI verified at 776x700: Foundation online, controlled error state on stopped backend, and recovery on refresh |
| Container image build, runtime and smoke test | Passed. Docker image built, container started successfully, and smoke test passed against http://127.0.0.1:5080. See submitted screenshots 15–18. |
