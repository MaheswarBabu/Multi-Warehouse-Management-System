This file is a merged representation of the entire codebase, combined into a single document by Repomix.

# File Summary

## Purpose
This file contains a packed representation of the entire repository's contents.
It is designed to be easily consumable by AI systems for analysis, code review,
or other automated processes.

## File Format
The content is organized as follows:
1. This summary section
2. Repository information
3. Directory structure
4. Repository files (if enabled)
5. Multiple file entries, each consisting of:
  a. A header with the file path (## File: path/to/file)
  b. The full contents of the file in a code block

## Usage Guidelines
- This file should be treated as read-only. Any changes should be made to the
  original repository files, not this packed version.
- When processing this file, use the file path to distinguish
  between different files in the repository.
- Be aware that this file may contain sensitive information. Handle it with
  the same level of security as you would the original repository.

## Notes
- Some files may have been excluded based on .gitignore rules and Repomix's configuration
- Binary files are not included in this packed representation. Please refer to the Repository Structure section for a complete list of file paths, including binary files
- Files matching patterns in .gitignore are excluded
- Files matching default ignore patterns are excluded
- Files are sorted by Git change count (files with more changes are at the bottom)

# Directory Structure
````
scripts/
  smoke.py
src/
  Warehouse.Web/
    wwwroot/
      index.html
      platform.css
      platform.js
    Program.cs
    Warehouse.Web.csproj
.dockerignore
.gitignore
Dockerfile
global.json
README.md
Warehouse.slnx
````

# Files

## File: scripts/smoke.py
````python
"""Check the foundation contracts against an already running local host."""

import argparse
import json
from urllib.error import HTTPError
from urllib.request import urlopen


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base_url", nargs="?", default="http://127.0.0.1:5080")
    base_url = parser.parse_args().base_url.rstrip("/")

    def get(path):
        with urlopen(base_url + path, timeout=5) as response:
            return response.headers.get_content_type(), response.read()

    content_type, health = get("/health/live")
    if content_type != "text/plain" or health.decode().strip() != "Healthy":
        raise RuntimeError("Unexpected liveness response")

    content_type, metadata = get("/api/v1/platform")
    expected = {
        "product": "Multi-Warehouse Management & Distribution Execution",
        "phase": "P00",
        "profile": "foundation",
        "version": "0.1.0",
    }
    if content_type != "application/json" or json.loads(metadata) != expected:
        raise RuntimeError("Unexpected platform metadata")

    content_type, page = get("/")
    if content_type != "text/html" or b'id="refresh"' not in page:
        raise RuntimeError("Status page is unavailable")
    for path, media_types in [
        ("/platform.css", {"text/css"}),
        ("/platform.js", {"text/javascript", "application/javascript"}),
    ]:
        content_type, asset = get(path)
        if content_type not in media_types or not asset:
            raise RuntimeError(f"Invalid asset response: {path}")

    try:
        get("/api/v1/receipts")
    except HTTPError as error:
        if error.code != 404:
            raise
    else:
        raise RuntimeError("Expected a 404 for the warehouse receipt route")

    print("PASS: liveness, platform metadata, UI and assets, warehouse receipt route returns 404")


if __name__ == "__main__":
    main()
````

## File: src/Warehouse.Web/wwwroot/index.html
````html
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>System status | Multi-Warehouse Management &amp; Distribution Execution</title>
  <link rel="stylesheet" href="/platform.css">
  <script src="/platform.js" defer></script>
</head>
<body>
  <main>
    <p class="product">Multi-Warehouse Management &amp; Distribution Execution</p>
    <h1>System status</h1>
    <section class="panel" aria-label="Foundation health">
      <div class="result" role="status" aria-atomic="true">
        <h2 id="status" data-state="pending">Checking system</h2>
        <p id="detail">Connecting to the platform and checking its liveness.</p>
      </div>
      <dl>
        <div><dt>Phase</dt><dd id="phase">—</dd></div>
        <div><dt>Version</dt><dd id="version">—</dd></div>
      </dl>
      <button id="refresh" type="button">Refresh status</button>
      <noscript>Enable JavaScript to check live status.</noscript>
    </section>
  </main>
</body>
</html>
````

## File: src/Warehouse.Web/wwwroot/platform.css
````css
:root {
  color-scheme: light;
  font-family: system-ui, sans-serif;
  color: #172923;
  background: #f3f6f1;
  --muted: #42594f;
  --border: #d3ddd5;
  --accent: #16543f;
}
*, *::before, *::after { box-sizing: border-box; }
body { margin: 0; }
main { max-width: 52rem; margin-inline: auto; padding: clamp(1.25rem, 6vw, 4rem); }
.product { color: var(--accent); font-weight: 650; margin: 0 0 0.5rem; }
h1 { font-size: clamp(2rem, 6vw, 3.5rem); line-height: 1.05; margin: 0 0 1.5rem; }
.panel {
  background: #fff;
  border: 1px solid var(--border);
  border-radius: 1rem;
  padding: clamp(1rem, 4vw, 2rem);
}
h2 { margin: 0 0 0.35rem; font-size: 1.25rem; }
h2[data-state="ready"] { color: var(--accent); }
h2[data-state="error"] { color: #932a21; }
.result p { margin: 0; line-height: 1.5; color: var(--muted); }
dl {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(7rem, 1fr));
  gap: 1rem;
  border-block: 1px solid var(--border);
  margin: 1.5rem 0;
  padding: 1rem 0;
}
dt { color: var(--muted); font-size: 0.875rem; }
dd { font-weight: 650; margin: 0.25rem 0 0; }
button {
  min-height: 2.75rem;
  padding: 0.5rem 1rem;
  border: 1px solid transparent;
  border-radius: 0.5rem;
  background: var(--accent);
  color: #fff;
  font: inherit;
  font-weight: 650;
  cursor: pointer;
}
button:disabled { opacity: 0.7; cursor: wait; }
button:focus-visible { outline: 3px solid #245ea3; outline-offset: 3px; }
noscript { display: block; margin-top: 1rem; }
````

## File: src/Warehouse.Web/wwwroot/platform.js
````javascript
"use strict";

const status = document.getElementById("status");
const detail = document.getElementById("detail");
const phase = document.getElementById("phase");
const version = document.getElementById("version");
const refresh = document.getElementById("refresh");

async function checkStatus() {
  refresh.disabled = true;
  status.dataset.state = "pending";
  status.textContent = "Checking system";
  detail.textContent = "Connecting to the platform and checking its liveness.";
  phase.textContent = "—";
  version.textContent = "—";

  try {
    const options = { cache: "no-store", signal: AbortSignal.timeout(5000) };
    const [health, metadata] = await Promise.all([
      fetch("/health/live", options),
      fetch("/api/v1/platform", options),
    ]);
    if (!health.ok || !metadata.ok) {
      throw new Error("System check failed");
    }

    const platform = await metadata.json();
    if (typeof platform.phase !== "string" || typeof platform.version !== "string") {
      throw new Error("Platform metadata is incomplete");
    }

    phase.textContent = platform.phase;
    version.textContent = platform.version;
    status.dataset.state = "ready";
    status.textContent = "Foundation online";
    detail.textContent = "The application responded to both checks.";
  } catch {
    status.dataset.state = "error";
    status.textContent = "Status unavailable";
    detail.textContent = "The application could not complete both checks. Refresh status to try again.";
  } finally {
    refresh.disabled = false;
  }
}

refresh.addEventListener("click", checkStatus);
checkStatus();
````

## File: src/Warehouse.Web/Program.cs
````csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapHealthChecks("/health/live");
app.MapGet("/api/v1/platform", () => TypedResults.Ok(new
{
    product = "Multi-Warehouse Management & Distribution Execution",
    phase = "P00",
    profile = "foundation",
    version = typeof(Program).Assembly.GetName().Version?.ToString(3)
}));

app.Run();
````

## File: src/Warehouse.Web/Warehouse.Web.csproj
````
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <Version>0.1.0</Version>
  </PropertyGroup>
</Project>
````

## File: .dockerignore
````
**/bin
**/obj
artifacts
.git
.env
````

## File: .gitignore
````
bin/
obj/
artifacts/
.vs/
.env
````

## File: Dockerfile
````dockerfile
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json ./
COPY src/Warehouse.Web/Warehouse.Web.csproj src/Warehouse.Web/
RUN dotnet restore src/Warehouse.Web/Warehouse.Web.csproj
COPY src/Warehouse.Web/ src/Warehouse.Web/
RUN dotnet publish src/Warehouse.Web/Warehouse.Web.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "Warehouse.Web.dll"]
````

## File: global.json
````json
{
  "sdk": {
    "version": "10.0.404",
    "rollForward": "latestFeature"
  }
}
````

## File: README.md
````markdown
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
| Browser visual/accessibility | Pending in this verification cycle |
| Container image and runtime | Pending. A container engine was unavailable. |
````

## File: Warehouse.slnx
````
<Solution>
  <Folder Name="/src/">
    <Project Path="src/Warehouse.Web/Warehouse.Web.csproj" />
  </Folder>
</Solution>
````
