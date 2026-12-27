#!/usr/bin/env bash
# Copyright (C) 2026 Eric Cadow
# SPDX-License-Identifier: GPL-3.0-or-later
set -euo pipefail

if [[ $# -ne 2 ]]; then
    echo "Usage: $0 <plugin-slug> <version>" >&2
    exit 1
fi

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PLUGIN_SLUG="$1"
PLUGIN_VERSION="$2"
TAG="${PLUGIN_SLUG}-v${PLUGIN_VERSION}"
ZIP_NAME="${PLUGIN_SLUG}_${PLUGIN_VERSION}.zip"
DIST_DIR="$ROOT_DIR/dist"
ZIP_PATH="$DIST_DIR/$ZIP_NAME"
NOTES_PATH="$DIST_DIR/release-notes.md"
ASSETS=("$ZIP_NAME" "$ZIP_NAME.sha256" "$ZIP_NAME.md5")

for cmd in gh md5sum sha256sum; do
    command -v "$cmd" >/dev/null 2>&1 || { echo "Error: required command '$cmd' not found." >&2; exit 1; }
done
for asset in "${ASSETS[@]}"; do
    [[ -f "$DIST_DIR/$asset" ]] || { echo "Error: missing release asset $asset" >&2; exit 1; }
done
[[ -f "$NOTES_PATH" ]] || { echo "Error: missing generated release notes." >&2; exit 1; }

EXPECTED_MD5="$(cat "$DIST_DIR/$ZIP_NAME.md5")"
EXPECTED_SHA256="$(awk '{print $1}' "$DIST_DIR/$ZIP_NAME.sha256")"
ACTUAL_MD5="$(md5sum "$ZIP_PATH" | awk '{print $1}')"
ACTUAL_SHA256="$(sha256sum "$ZIP_PATH" | awk '{print $1}')"
[[ "$ACTUAL_MD5" == "$EXPECTED_MD5" ]] || { echo "Error: local MD5 sidecar mismatch." >&2; exit 1; }
[[ "$ACTUAL_SHA256" == "$EXPECTED_SHA256" ]] || { echo "Error: local SHA-256 sidecar mismatch." >&2; exit 1; }

RELEASE_EXISTS=false
if gh release view "$TAG" --json url >/dev/null 2>&1; then
    RELEASE_EXISTS=true
    echo "Release $TAG already exists; validating its assets before reuse."
fi

if [[ "$RELEASE_EXISTS" == true ]]; then
    gh release view "$TAG" --json assets --jq '.assets[].name' > "$DIST_DIR/existing-assets.txt"

    # Verify every existing asset before making any changes. A matching release
    # is a successful resume point; different bytes are never overwritten.
    for asset in "${ASSETS[@]}"; do
        if grep -Fxq "$asset" "$DIST_DIR/existing-assets.txt"; then
            DOWNLOAD_DIR="$DIST_DIR/existing/$asset"
            rm -rf "$DOWNLOAD_DIR"
            mkdir -p "$DOWNLOAD_DIR"
            gh release download "$TAG" --pattern "$asset" --dir "$DOWNLOAD_DIR" --clobber
            case "$asset" in
                "$ZIP_NAME")
                    DOWNLOADED_MD5="$(md5sum "$DOWNLOAD_DIR/$asset" | awk '{print $1}')"
                    DOWNLOADED_SHA256="$(sha256sum "$DOWNLOAD_DIR/$asset" | awk '{print $1}')"
                    if [[ "$DOWNLOADED_MD5" != "$EXPECTED_MD5" || "$DOWNLOADED_SHA256" != "$EXPECTED_SHA256" ]]; then
                        echo "Error: existing $TAG zip checksum differs from the deterministic build; refusing to overwrite it." >&2
                        exit 1
                    fi
                    ;;
                "$ZIP_NAME.sha256")
                    if ! cmp -s "$DIST_DIR/$asset" "$DOWNLOAD_DIR/$asset"; then
                        echo "Error: existing SHA-256 sidecar differs from the deterministic build." >&2
                        exit 1
                    fi
                    ;;
                "$ZIP_NAME.md5")
                    if ! cmp -s "$DIST_DIR/$asset" "$DOWNLOAD_DIR/$asset"; then
                        echo "Error: existing MD5 sidecar differs from the deterministic build." >&2
                        exit 1
                    fi
                    ;;
            esac
        fi
    done

    MISSING_ASSETS=()
    for asset in "${ASSETS[@]}"; do
        grep -Fxq "$asset" "$DIST_DIR/existing-assets.txt" || MISSING_ASSETS+=("$DIST_DIR/$asset")
    done
    if [[ ${#MISSING_ASSETS[@]} -gt 0 ]]; then
        gh release upload "$TAG" "${MISSING_ASSETS[@]}"
    fi
    gh release edit "$TAG" --draft=false --latest=false --notes-file "$NOTES_PATH"
else
    gh release create "$TAG" \
        "$ZIP_PATH" \
        "$DIST_DIR/$ZIP_NAME.sha256" \
        "$DIST_DIR/$ZIP_NAME.md5" \
        --verify-tag \
        --draft=false \
        --latest=false \
        --title "$PLUGIN_SLUG v$PLUGIN_VERSION" \
        --notes-file "$NOTES_PATH"
fi

gh release view "$TAG" --json url --jq '.url'
