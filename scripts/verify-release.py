#!/usr/bin/env python3
# Copyright (C) 2026 Eric Cadow
# SPDX-License-Identifier: GPL-3.0-or-later
"""Verify the published manifest and downloadable Jellyfin plugin archive."""

import argparse
import hashlib
import io
import json
import os
from pathlib import PurePosixPath
import time
from urllib.request import Request, urlopen
import zipfile


def fetch(url: str, method: str = "GET") -> bytes:
    request = Request(url, method=method, headers={"User-Agent": "jellyfin-plugins-release-verifier"})
    if not url.startswith("https://") and not url.startswith("http://127.0.0.1:"):
        raise ValueError(f"Refusing non-HTTPS verification URL: {url}")
    with urlopen(request, timeout=60) as response:  # noqa: S310 - validated scheme above
        if response.status != 200:
            raise RuntimeError(f"{method} {url} returned HTTP {response.status}")
        return response.read()


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--manifest-url", required=True)
    parser.add_argument("--source-url", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--expected-md5", required=True)
    parser.add_argument("--expected-sha256", required=True)
    args = parser.parse_args()
    metadata = json.loads(os.environ["METADATA_JSON"])

    manifest = None
    version_entry = None
    for attempt in range(12):
        manifest = json.loads(fetch(args.manifest_url))
        plugin = next((p for p in manifest if p.get("guid", "").lower() == metadata["guid"].lower()), None)
        version_entry = next(
            (v for v in (plugin or {}).get("versions", []) if v.get("version") == args.version),
            None,
        )
        if version_entry is not None:
            break
        if attempt < 11:
            time.sleep(5)
    if version_entry is None:
        raise RuntimeError(f"Published manifest does not contain {metadata['name']} {args.version}")
    if version_entry.get("sourceUrl") != args.source_url:
        raise RuntimeError("Manifest sourceUrl does not match the expected release asset URL")
    if version_entry.get("checksum", "").lower() != args.expected_md5.lower():
        raise RuntimeError("Manifest MD5 differs from the deterministic package")
    if version_entry.get("targetAbi") != metadata["targetAbi"]:
        raise RuntimeError("Manifest targetAbi differs from build.yaml")

    # Confirm the URL responds before downloading and validating the bytes.
    fetch(args.source_url, method="HEAD")
    package = fetch(args.source_url)
    actual_md5 = hashlib.md5(package).hexdigest()  # noqa: S324 - Jellyfin manifest compatibility
    actual_sha256 = hashlib.sha256(package).hexdigest()
    if actual_md5.lower() != args.expected_md5.lower():
        raise RuntimeError("Downloaded zip MD5 differs from the release checksum")
    if actual_sha256.lower() != args.expected_sha256.lower():
        raise RuntimeError("Downloaded zip SHA-256 differs from the release checksum")

    with zipfile.ZipFile(io.BytesIO(package)) as archive:
        names = archive.namelist()
        if len(names) != len(set(names)):
            raise RuntimeError("Zip contains duplicate entries")
        for name in names:
            path = PurePosixPath(name)
            if path.is_absolute() or ".." in path.parts or len(path.parts) != 1 or name.endswith("/"):
                raise RuntimeError(f"Zip is not a safe flat archive: {name}")
        expected_files = set(metadata.get("artifacts", [])) | {"meta.json"}
        if set(names) != expected_files:
            raise RuntimeError(f"Zip entries {sorted(names)} do not match expected {sorted(expected_files)}")
        packaged_meta = json.loads(archive.read("meta.json"))

    for key, expected in (
        ("version", args.version),
        ("guid", metadata["guid"]),
        ("targetAbi", metadata["targetAbi"]),
    ):
        if packaged_meta.get(key) != expected:
            raise RuntimeError(f"Packaged meta.json {key} differs from build.yaml")

    print(
        f"Verified {metadata['name']} {args.version}: manifest, release asset, "
        f"MD5 {actual_md5}, SHA-256 {actual_sha256}, flat zip, and meta.json."
    )


if __name__ == "__main__":
    main()
