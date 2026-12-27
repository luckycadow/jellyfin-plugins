#!/usr/bin/env bash
# Copyright (C) 2026 Eric Cadow
# SPDX-License-Identifier: GPL-3.0-or-later
set -euo pipefail
export LC_ALL=C
export TZ=UTC

if [[ $# -lt 1 || $# -gt 2 ]]; then
    echo "Usage: $0 <plugin-dir> [version]" >&2
    exit 1
fi

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PLUGIN_DIR="$(cd "$ROOT_DIR/$1" 2>/dev/null && pwd || (cd "$1" && pwd))"
BUILD_YAML="$PLUGIN_DIR/build.yaml"
BUILD_YAML_MODULE="$ROOT_DIR/scripts/build-yaml.mjs"
SLUG="$(basename "$PLUGIN_DIR")"
VERSION_ARG="${2:-}"

if [[ ! -f "$BUILD_YAML" ]]; then
    echo "Error: build.yaml not found at $BUILD_YAML" >&2
    exit 1
fi

for cmd in dotnet node python3 md5sum sha256sum; do
    if ! command -v "$cmd" >/dev/null 2>&1; then
        echo "Error: required command '$cmd' not found." >&2
        exit 1
    fi
done

METADATA_JSON="$(node --input-type=module -e '
import { pathToFileURL } from "node:url";
const { loadBuildYaml } = await import(pathToFileURL(process.argv[1]).href);
const meta = await loadBuildYaml(process.argv[2]);
console.log(JSON.stringify(meta));
' "$BUILD_YAML_MODULE" "$BUILD_YAML")"

get_field() {
    node --input-type=module -e '
const m = JSON.parse(process.argv[1]);
console.log(m[process.argv[2]] ?? "");
' "$METADATA_JSON" "$1"
}

BUILD_YAML_VERSION="$(get_field version)"
VERSION="${VERSION_ARG:-$BUILD_YAML_VERSION}"
TARGET_ABI="$(get_field targetAbi)"
PROJECT_REL="$(get_field project)"
PROJECT="$PLUGIN_DIR/$PROJECT_REL"

if [[ -n "$VERSION_ARG" && "$VERSION_ARG" != "$BUILD_YAML_VERSION" ]]; then
    echo "Error: requested version '$VERSION_ARG' does not match build.yaml version '$BUILD_YAML_VERSION'." >&2
    exit 1
fi

if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo "Error: version must be 4-part numeric (e.g. 1.2.0.0), got '$VERSION'." >&2
    exit 1
fi

if [[ ! "$TARGET_ABI" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo "Error: targetAbi must be 4-part numeric (e.g. 12.0.0.0), got '$TARGET_ABI'." >&2
    exit 1
fi

if [[ -z "$PROJECT_REL" || ! -f "$PROJECT" ]]; then
    echo "Error: invalid project in $BUILD_YAML" >&2
    exit 1
fi

# Use an explicit reproducible-build epoch when supplied. In a git checkout,
# default to the source commit time so repeated local packages are identical.
if [[ -z "${SOURCE_DATE_EPOCH:-}" ]]; then
    SOURCE_DATE_EPOCH="$(git -C "$ROOT_DIR" log -1 --format=%ct 2>/dev/null || date -u +%s)"
fi
if [[ ! "$SOURCE_DATE_EPOCH" =~ ^[0-9]+$ ]]; then
    echo "Error: SOURCE_DATE_EPOCH must be a non-negative integer." >&2
    exit 1
fi
export SOURCE_DATE_EPOCH
TIMESTAMP="$(date -u -d "@$SOURCE_DATE_EPOCH" +"%Y-%m-%dT%H:%M:%SZ")"

DIST_DIR="$ROOT_DIR/dist"
PUBLISH_DIR="$DIST_DIR/publish/$SLUG"
STAGE_DIR="$DIST_DIR/stage/$SLUG"
ZIP_NAME="${SLUG}_${VERSION}.zip"
ZIP_PATH="$DIST_DIR/$ZIP_NAME"

rm -rf "$PUBLISH_DIR" "$STAGE_DIR" "$ZIP_PATH" "${ZIP_PATH}.md5" "${ZIP_PATH}.sha256"
mkdir -p "$PUBLISH_DIR" "$STAGE_DIR"

dotnet publish "$PROJECT" \
    --configuration Release \
    --output "$PUBLISH_DIR" \
    --nologo \
    -p:AssemblyVersion="$VERSION" \
    -p:FileVersion="$VERSION" \
    -p:Version="$VERSION" \
    -p:Deterministic=true \
    -p:ContinuousIntegrationBuild=true

mapfile -t ARTIFACTS < <(node --input-type=module -e '
const m = JSON.parse(process.argv[1]);
for (const a of (m.artifacts || [])) console.log(a);
' "$METADATA_JSON")

if [[ ${#ARTIFACTS[@]} -eq 0 ]]; then
    echo "Error: no artifacts listed in $BUILD_YAML" >&2
    exit 1
fi

for artifact in "${ARTIFACTS[@]}"; do
    if [[ ! -f "$PUBLISH_DIR/$artifact" ]]; then
        echo "Error: expected artifact not found: $PUBLISH_DIR/$artifact" >&2
        exit 1
    fi
    cp "$PUBLISH_DIR/$artifact" "$STAGE_DIR/$artifact"
done

node --input-type=module -e '
import { writeFileSync } from "node:fs";
const m = JSON.parse(process.argv[1]);
const meta = {
    category: m.category,
    changelog: m.changelog,
    description: m.description,
    guid: m.guid,
    name: m.name,
    overview: m.overview,
    owner: m.owner,
    targetAbi: m.targetAbi,
    timestamp: process.argv[2],
    version: process.argv[3]
};
if (m.imageUrl) {
    meta.imageUrl = m.imageUrl;
}
writeFileSync(process.argv[4], JSON.stringify(meta, null, 2) + "\n", "utf8");
' "$METADATA_JSON" "$TIMESTAMP" "$VERSION" "$STAGE_DIR/meta.json"

# Normalize entry order, timestamps, and Unix permissions. No directory
# entries are emitted: Jellyfin expects a flat archive containing DLLs/meta.json.
python3 - "$STAGE_DIR" "$ZIP_PATH" "$SOURCE_DATE_EPOCH" <<'PY'
import os
from pathlib import Path
import sys
import time
import zipfile

stage = Path(sys.argv[1])
destination = Path(sys.argv[2])
epoch = int(sys.argv[3])
zip_epoch = min(max(epoch, 315532800), 4354819198)  # ZIP range: 1980-01-01..2107-12-31
date_time = time.gmtime(zip_epoch)[:6]
files = sorted((p for p in stage.iterdir() if p.is_file()), key=lambda p: p.name)
with zipfile.ZipFile(destination, "w") as archive:
    for path in files:
        info = zipfile.ZipInfo(path.name, date_time=date_time)
        info.create_system = 3
        info.compress_type = zipfile.ZIP_DEFLATED
        info.external_attr = 0o100644 << 16
        info.extra = b""
        info.comment = b""
        archive.writestr(info, path.read_bytes(), compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
PY

MD5_HASH="$(md5sum "$ZIP_PATH" | awk '{print $1}')"
printf '%s\n' "$MD5_HASH" > "${ZIP_PATH}.md5"
(cd "$DIST_DIR" && sha256sum "$ZIP_NAME" > "${ZIP_NAME}.sha256")

echo "Packaged: $ZIP_PATH"
echo "Timestamp: $TIMESTAMP"
echo "MD5:      $MD5_HASH"
echo "SHA256:   $(cat "${ZIP_PATH}.sha256")"
