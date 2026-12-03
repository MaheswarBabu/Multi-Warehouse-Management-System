"""Check the foundation contracts against an already running local host."""

import argparse
import json
from urllib.error import HTTPError
from urllib.request import urlopen


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base_url", nargs="?", default="http://127.0.0.1:5080")
    parser.add_argument(
        "--phase",
        choices=["P00", "P01"],
        default=None,
        help="Expected phase contract (default: auto-detect supported phase P00 or P01)",
    )
    args = parser.parse_args()
    base_url = args.base_url.rstrip("/")

    def get(path):
        with urlopen(base_url + path, timeout=5) as response:
            return response.headers.get_content_type(), response.read()

    content_type, health = get("/health/live")
    if content_type != "text/plain" or health.decode().strip() != "Healthy":
        raise RuntimeError("Unexpected liveness response")

    content_type, metadata = get("/api/v1/platform")
    if content_type != "application/json":
        raise RuntimeError("Unexpected platform metadata")
    payload = json.loads(metadata)
    valid_contracts = {
        "P00": "foundation",
        "P01": "facility-stock-identity",
    }
    if (
        payload.get("product") != "Multi-Warehouse Management & Distribution Execution"
        or payload.get("version") != "0.1.0"
    ):
        raise RuntimeError("Unexpected platform metadata")

    phase = payload.get("phase")
    profile = payload.get("profile")

    if args.phase:
        if phase != args.phase or profile != valid_contracts.get(args.phase):
            raise RuntimeError("Unexpected platform metadata")
    else:
        if phase not in valid_contracts or profile != valid_contracts[phase]:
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

    if phase == "P01":
        ready_type, ready_body = get("/health/ready")
        if ready_type != "text/plain" or ready_body.decode().strip() != "Healthy":
            raise RuntimeError("Unexpected readiness response")

        for protected_path in [
            "/api/v1/users",
            "/api/v1/audit/identity",
            "/api/v1/history/master-data?organizationId=00000000-0000-0000-0000-000000000000",
        ]:
            try:
                get(protected_path)
            except HTTPError as error:
                if error.code != 401:
                    raise RuntimeError(f"Expected 401 for unauthenticated {protected_path}, got {error.code}")
            else:
                raise RuntimeError(f"Expected 401 for unauthenticated {protected_path}")

    print("PASS: liveness, platform metadata, UI and assets, warehouse receipt route returns 404")


if __name__ == "__main__":
    main()
