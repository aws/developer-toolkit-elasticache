# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0
# ruff: noqa: INP001, T201, S310, S314  # CLI: prints, parses our own csproj, fixed https URLs

import argparse
import http.client
import json
import re
import time
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PACKAGE_ID = "AWS.DeveloperToolkit.ElastiCache"
CSPROJ = ROOT / "dotnet" / "src" / PACKAGE_ID / f"{PACKAGE_ID}.csproj"
CHANGELOG = ROOT / "dotnet" / "CHANGELOG.md"
RELEASE_VERSION = re.compile(r"^\d+\.\d+\.\d+$")
NUGET = "https://api.nuget.org/v3-flatcontainer"
# nuget.org usually indexes a new version within a few minutes.
SMOKE_ATTEMPTS = 30
SMOKE_RETRY_SECONDS = 30


def fail(message: str) -> None:
    raise SystemExit(f"::error::{message}")


def csproj_version() -> str:
    value = ET.parse(CSPROJ).getroot().findtext("PropertyGroup/Version")
    if not value:
        fail(f"<Version> is missing from {CSPROJ.relative_to(ROOT)}")
    return value


def verify(version: str) -> None:
    packaged = csproj_version()
    if version != packaged:
        fail(f"Requested version {version} does not match the csproj version {packaged}.")
    if not RELEASE_VERSION.fullmatch(version):
        fail(
            f"Version {version} is a prerelease. Only release versions (X.Y.Z) are published."
        )
    heading = re.compile(rf"^## \[{re.escape(version)}\]", re.MULTILINE)
    if not CHANGELOG.is_file() or not heading.search(CHANGELOG.read_text()):
        fail(f"dotnet/CHANGELOG.md has no [{version}] entry.")
    print(f"Publishing version {version}.")


def smoke(version: str) -> None:
    url = f"{NUGET}/{PACKAGE_ID.lower()}/index.json"
    for attempt in range(1, SMOKE_ATTEMPTS + 1):
        if version in published_versions(url):
            print(f"Smoke test passed for {PACKAGE_ID} {version}.")
            return
        if attempt == SMOKE_ATTEMPTS:
            fail(f"{PACKAGE_ID} {version} is not on nuget.org.")
        print(
            f"attempt {attempt}/{SMOKE_ATTEMPTS}: not on nuget.org yet; "
            f"retrying in {SMOKE_RETRY_SECONDS}s",
            flush=True,
        )
        time.sleep(SMOKE_RETRY_SECONDS)


def published_versions(url: str) -> list[str]:
    try:
        with urllib.request.urlopen(url, timeout=30) as response:
            return json.load(response).get("versions", [])
    except (OSError, http.client.HTTPException, ValueError):
        return []


def main() -> None:
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("verify").add_argument("version")
    commands.add_parser("smoke").add_argument("version")
    args = parser.parse_args()
    if args.command == "verify":
        verify(args.version)
    elif args.command == "smoke":
        smoke(args.version)


if __name__ == "__main__":
    main()
