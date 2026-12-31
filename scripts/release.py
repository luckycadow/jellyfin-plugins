#!/usr/bin/env python3
# Copyright (C) 2026 Eric Cadow
# SPDX-License-Identifier: GPL-3.0-or-later
"""Discover, release, and verify Jellyfin plugins using stdlib Python only."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import urllib.parse
import urllib.request
import zipfile

FOUR_PART_VERSION_RE = re.compile(r"^\d+\.\d+\.\d+\.\d+$")
FULL_SHA_RE = re.compile(r"^[0-9a-f]{40}$")
PLAN_KEYS = {"main_sha", "items"}
ITEM_KEYS = {"slug", "version", "guid", "tag", "pending"}


class ReleaseError(RuntimeError):
    """Raised when release discovery, validation, publication, or cleanup fails."""


class SameHostAuthRedirect(urllib.request.HTTPRedirectHandler):
    """Do not forward GitHub credentials to a CDN or another host."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        redirected = super().redirect_request(req, fp, code, msg, headers, newurl)
        if redirected and urllib.parse.urlsplit(newurl).hostname != urllib.parse.urlsplit(req.full_url).hostname:
            redirected.remove_header("Authorization")
        return redirected


def run(cmd, *, cwd=None, env=None, check=True):
    """Run a command without a shell and return CompletedProcess."""
    result = subprocess.run(cmd, cwd=cwd, env=env, text=True, capture_output=True)
    if check and result.returncode != 0:
        detail = result.stderr.strip() or result.stdout.strip() or f"exit {result.returncode}"
        raise ReleaseError(f"Command failed ({' '.join(map(str, cmd))}): {detail}")
    return result


def git(repo, *args, check=True):
    return run(["git", "-C", str(repo), *args], check=check).stdout.strip()


def load_build_yaml(root_dir, path):
    """Parse build.yaml via the orchestrating checkout's build-yaml.mjs."""
    output = run(["node", str(root_dir / "scripts" / "build-yaml.mjs"), str(path)]).stdout
    try:
        meta = json.loads(output)
    except json.JSONDecodeError as exc:
        raise ReleaseError(f"Invalid JSON from build-yaml.mjs for {path}: {exc}") from exc
    if not isinstance(meta, dict):
        raise ReleaseError(f"Expected JSON object from build-yaml.mjs for {path}.")
    version = meta.get("version")
    guid = meta.get("guid")
    if not isinstance(version, str) or not FOUR_PART_VERSION_RE.match(version):
        raise ReleaseError(f"Invalid or missing 4-part version in {path}: {version!r}")
    if not isinstance(guid, str) or not guid:
        raise ReleaseError(f"Invalid or missing guid in {path}: {guid!r}")
    return meta


def parse_manifest(raw_text, source="manifest.json"):
    try:
        manifest = json.loads(raw_text)
    except json.JSONDecodeError as exc:
        raise ReleaseError(f"Invalid JSON in {source}: {exc}") from exc
    if not isinstance(manifest, list):
        raise ReleaseError(f"{source} must be a JSON array.")
    return manifest


def read_origin_manifest(root_dir):
    manifest_raw = run(["git", "-C", str(root_dir), "show", "origin/main:manifest.json"]).stdout
    return parse_manifest(manifest_raw, source="origin/main:manifest.json")


def manifest_contains_version(manifest, guid, version):
    for plugin in manifest:
        if not isinstance(plugin, dict):
            raise ReleaseError("manifest.json entries must be JSON objects.")
        versions = plugin.get("versions", [])
        if versions is None:
            versions = []
        if not isinstance(versions, list):
            raise ReleaseError("manifest.json plugin 'versions' must be a JSON array.")
        if plugin.get("guid") == guid:
            for entry in versions:
                if not isinstance(entry, dict):
                    raise ReleaseError("manifest.json version entries must be JSON objects.")
                if entry.get("version") == version:
                    return True
    return False


def validate_release_inventory(raw_json):
    """Validate gh release list payload and return {tagName: isDraft}."""
    try:
        releases = json.loads(raw_json)
    except json.JSONDecodeError as exc:
        raise ReleaseError(f"Invalid JSON from gh release list: {exc}") from exc
    if not isinstance(releases, list):
        raise ReleaseError("Expected JSON array from gh release list.")
    inventory = {}
    for entry in releases:
        if (
            not isinstance(entry, dict)
            or not isinstance(entry.get("tagName"), str)
            or not entry["tagName"]
            or not isinstance(entry.get("isDraft"), bool)
        ):
            raise ReleaseError("Invalid release entry from gh release list.")
        tag = entry["tagName"]
        if tag in inventory:
            raise ReleaseError(f"Duplicate release tag {tag} from gh release list.")
        inventory[tag] = entry["isDraft"]
    return inventory


def inspect_release(tag):
    """Return ('absent'|'draft'|'published', target_commitish) or fail closed."""
    result = run(["gh", "release", "view", tag, "--json", "isDraft,targetCommitish"], check=False)
    if result.returncode != 0:
        if "release not found" in result.stderr.lower():
            return "absent", ""
        detail = result.stderr.strip() or result.stdout.strip()
        raise ReleaseError(
            f"Failed to inspect release {tag} (exit {result.returncode})"
            + (f": {detail}" if detail else ".")
        )
    try:
        payload = json.loads(result.stdout)
    except json.JSONDecodeError as exc:
        raise ReleaseError(f"Invalid JSON from gh release view for {tag}: {exc}") from exc
    target = payload.get("targetCommitish") if isinstance(payload, dict) else None
    if (
        not isinstance(payload, dict)
        or not isinstance(payload.get("isDraft"), bool)
        or (target is not None and not isinstance(target, str))
    ):
        raise ReleaseError(f"Invalid release payload from gh release view for {tag}.")
    return ("draft" if payload["isDraft"] else "published"), (target or "")


def version_key(version):
    return tuple(int(part) for part in version.split("."))


def validate_plan(data):
    """Strictly validate release-plan.json structure and invariants."""
    if not isinstance(data, dict) or set(data.keys()) != PLAN_KEYS:
        raise ReleaseError("Invalid release plan: expected object with keys 'main_sha' and 'items'.")
    main_sha = data["main_sha"]
    if not isinstance(main_sha, str) or not FULL_SHA_RE.match(main_sha):
        raise ReleaseError(f"Invalid release plan main_sha: {main_sha!r}")
    items = data["items"]
    if not isinstance(items, list):
        raise ReleaseError("Invalid release plan: 'items' must be a JSON array.")
    seen_tags = set()
    for item in items:
        if not isinstance(item, dict) or set(item.keys()) != ITEM_KEYS:
            raise ReleaseError("Invalid release plan item: unexpected or missing keys.")
        slug, version, guid, tag, pending = (
            item["slug"],
            item["version"],
            item["guid"],
            item["tag"],
            item["pending"],
        )
        if not isinstance(slug, str) or not slug or "/" in slug or "\\" in slug:
            raise ReleaseError(f"Invalid release plan slug: {slug!r}")
        if not isinstance(version, str) or not FOUR_PART_VERSION_RE.match(version):
            raise ReleaseError(f"Invalid release plan version: {version!r}")
        if not isinstance(guid, str) or not guid:
            raise ReleaseError(f"Invalid release plan guid: {guid!r}")
        if not isinstance(tag, str) or tag != f"{slug}-v{version}":
            raise ReleaseError(f"Invalid release plan tag {tag!r} for {slug} {version}.")
        if not isinstance(pending, bool):
            raise ReleaseError(f"Invalid release plan pending flag for {tag}: {pending!r}")
        if tag in seen_tags:
            raise ReleaseError(f"Duplicate release plan tag: {tag}")
        seen_tags.add(tag)
    return data


def discover_plan(root_dir, plan_path, github_env_path=None):
    """Discover current and earlier published releases and write a typed JSON plan."""
    git(root_dir, "fetch", "origin", "main")
    git(root_dir, "fetch", "--tags", "origin")
    main_sha = git(root_dir, "rev-parse", "HEAD")
    if not FULL_SHA_RE.match(main_sha):
        raise ReleaseError(f"Invalid HEAD commit SHA: {main_sha!r}")

    inventory = validate_release_inventory(
        run(["gh", "release", "list", "--limit", "1000", "--json", "isDraft,tagName"]).stdout
    )
    manifest = read_origin_manifest(root_dir)

    items = []
    seen_tags = set()
    with tempfile.TemporaryDirectory() as metadata_dir:
        for build_yaml in sorted((root_dir / "plugins").glob("*/build.yaml")):
            slug = build_yaml.parent.name
            build_yaml_rel = f"plugins/{slug}/build.yaml"
            current_meta = load_build_yaml(root_dir, build_yaml)
            current_version = current_meta["version"]
            current_guid = current_meta["guid"]
            current_tag = f"{slug}-v{current_version}"
            prefix = f"{slug}-v"

            # Reconcile earlier published releases oldest-first even after build.yaml advances.
            # Drafts are only resumed for the current build.yaml tag.
            published_tags = sorted(
                (
                    tag
                    for tag, is_draft in inventory.items()
                    if not is_draft
                    and tag.startswith(prefix)
                    and FOUR_PART_VERSION_RE.match(tag[len(prefix) :])
                ),
                key=lambda tag: version_key(tag[len(prefix) :]),
            )
            tags = list(published_tags)
            if current_tag not in published_tags:
                tags.append(current_tag)

            for tag in tags:
                if tag in seen_tags:
                    continue
                seen_tags.add(tag)

                if tag == current_tag:
                    version, guid = current_version, current_guid
                else:
                    tagged_yaml = Path(metadata_dir) / f"{tag}.yaml"
                    tagged_yaml.write_text(
                        run(["git", "-C", str(root_dir), "show", f"{tag}^{{commit}}:{build_yaml_rel}"]).stdout,
                        encoding="utf-8",
                    )
                    tagged_meta = load_build_yaml(root_dir, tagged_yaml)
                    version, guid = tagged_meta["version"], tagged_meta["guid"]
                    if tag != f"{slug}-v{version}":
                        raise ReleaseError(f"{tag} resolves to build.yaml version {version}.")

                in_manifest = manifest_contains_version(manifest, guid, version)
                is_published = inventory.get(tag) is False
                pending = not (is_published and in_manifest)
                if pending:
                    print(f"Queued {slug} {version} (published={str(is_published).lower()}, in_manifest={str(in_manifest).lower()}).")
                else:
                    print(f"{tag} is published and listed; skipping tests/build and retrying public verification.")
                items.append({
                    "slug": slug,
                    "version": version,
                    "guid": guid,
                    "tag": tag,
                    "pending": pending,
                })

    plan = validate_plan({"main_sha": main_sha, "items": items})
    plan_path.parent.mkdir(parents=True, exist_ok=True)
    plan_path.write_text(json.dumps(plan, indent=2) + "\n", encoding="utf-8")

    if github_env_path is not None:
        has_items = "true" if items else "false"
        has_pending = "true" if any(item["pending"] for item in items) else "false"
        with open(github_env_path, "a", encoding="utf-8") as handle:
            handle.write(f"HAS_ITEMS={has_items}\n")
            handle.write(f"HAS_PENDING={has_pending}\n")
    return plan


def resolve_remote_tag_sha(root_dir, tag):
    output = git(root_dir, "ls-remote", "--tags", "origin", f"refs/tags/{tag}", f"refs/tags/{tag}^{{}}")
    peeled = ""
    direct = ""
    for line in output.splitlines():
        parts = line.split()
        if len(parts) != 2:
            continue
        sha, ref = parts
        if ref == f"refs/tags/{tag}^{{}}":
            peeled = sha
        elif ref == f"refs/tags/{tag}":
            direct = sha
    return peeled or direct


def remove_worktree(root_dir, path):
    if path.exists():
        run(["git", "-C", str(root_dir), "worktree", "remove", "--force", str(path)], check=False)


def apply_item(root_dir, main_sha, item, *, repository, runner_temp, is_private, token):
    slug = item["slug"]
    version = item["version"]
    guid = item["guid"]
    tag = item["tag"]
    build_yaml_rel = f"plugins/{slug}/build.yaml"
    zip_name = f"{slug}_{version}.zip"

    release_state, target_commitish = inspect_release(tag)
    git(root_dir, "fetch", "origin", "main")
    manifest = read_origin_manifest(root_dir)

    if release_state == "published" and manifest_contains_version(manifest, guid, version):
        print(f"{tag} is published and listed; verifying without rebuilding.")
        verify_release(repository, guid, version, tag, is_private=is_private, token=token)
        return

    if not item["pending"]:
        raise ReleaseError(
            f"{tag} was planned as verification-only (pending=false) but is no longer "
            f"published and listed in manifest.json (state={release_state}); rerun the workflow."
        )

    git(root_dir, "fetch", "--tags", "origin")
    current_main_sha = git(root_dir, "rev-parse", "origin/main")
    tag_sha = resolve_remote_tag_sha(root_dir, tag)
    if tag_sha:
        release_sha = tag_sha
    elif release_state == "draft" and FULL_SHA_RE.match(target_commitish):
        release_sha = target_commitish
    elif release_state == "absent":
        release_sha = main_sha
    else:
        raise ReleaseError(
            f"{release_state} release {tag} has no remote tag or immutable full-SHA target. "
            "Delete the draft or repair its provenance manually; the workflow will not guess or move a tag."
        )

    if run(["git", "-C", str(root_dir), "cat-file", "-e", f"{release_sha}^{{commit}}"], check=False).returncode != 0:
        raise ReleaseError(f"Release commit {release_sha} for {tag} is not available locally.")
    if run(["git", "-C", str(root_dir), "merge-base", "--is-ancestor", release_sha, current_main_sha], check=False).returncode != 0:
        raise ReleaseError(
            f"Release commit {release_sha} for {tag} is not an ancestor of origin/main ({current_main_sha})."
        )

    build_dir = runner_temp / f"release-build-{slug}"
    manifest_dir = runner_temp / f"release-manifest-{slug}"
    remove_worktree(root_dir, build_dir)
    remove_worktree(root_dir, manifest_dir)

    try:
        git(root_dir, "worktree", "add", "--detach", str(build_dir), release_sha)
        # Always parse build.yaml using the orchestrating checkout's build-yaml.mjs
        # so historical tags without CLI mode remain readable.
        release_meta = load_build_yaml(root_dir, build_dir / build_yaml_rel)
        if release_meta["version"] != version or release_meta["guid"] != guid:
            raise ReleaseError(
                f"{tag} resolves to {release_sha}, whose build.yaml identity is "
                f"{release_meta['guid']} {release_meta['version']}; expected {guid} {version}."
            )

        epoch = git(build_dir, "log", "-1", "--format=%ct", "HEAD")
        print(f"Building {tag} from immutable commit {release_sha} (epoch {epoch}).")
        build_env = os.environ.copy()
        build_env["SOURCE_DATE_EPOCH"] = epoch
        build_env["LC_ALL"] = "C"
        build_env["TZ"] = "UTC"
        run([str(build_dir / "scripts" / "package-plugin.sh"), f"plugins/{slug}", version], cwd=build_dir, env=build_env)
        run(
            [
                "node", "scripts/release-notes.mjs",
                "--build-yaml", build_yaml_rel,
                "--version", version,
                "--repository", repository,
                "--output", "dist/release-notes.md",
            ],
            cwd=build_dir,
            env=build_env,
        )

        zip_path = build_dir / "dist" / zip_name
        zip_md5 = Path(f"{zip_path}.md5").read_text(encoding="utf-8").strip()
        zip_sha256 = Path(f"{zip_path}.sha256").read_text(encoding="utf-8").split()[0]
        with zipfile.ZipFile(zip_path) as archive:
            timestamp = json.loads(archive.read("meta.json"))["timestamp"]

        if release_state == "draft":
            run(["gh", "release", "upload", tag, str(zip_path), "--clobber"])
            run(["gh", "release", "edit", tag, "--draft=false", "--latest=false"])
        elif release_state == "published":
            with tempfile.TemporaryDirectory(dir=runner_temp, prefix="published-asset.") as download_dir:
                run(["gh", "release", "download", tag, "--pattern", zip_name, "--dir", download_dir])
                existing_sha256 = hashlib.sha256((Path(download_dir) / zip_name).read_bytes()).hexdigest()
            if existing_sha256 != zip_sha256:
                raise ReleaseError(
                    f"Published asset SHA-256 ({existing_sha256}) does not match "
                    f"the package from {release_sha} ({zip_sha256})."
                )
            print(f"Published release {tag} matches the package from {release_sha}; resuming manifest update.")
        else:
            notes_path = build_dir / "dist" / "release-notes.md"
            if tag_sha:
                run(["gh", "release", "create", tag, "--draft", "--verify-tag", "--title", tag, "--notes-file", str(notes_path)])
            else:
                run(["gh", "release", "create", tag, "--draft", "--target", release_sha, "--title", tag, "--notes-file", str(notes_path)])
            run(["gh", "release", "upload", tag, str(zip_path)])
            run(["gh", "release", "edit", tag, "--draft=false", "--latest=false"])

        # Always start the manifest update from the latest origin/main in an isolated worktree.
        source_url = f"https://github.com/{repository}/releases/download/{tag}/{zip_name}"
        git(root_dir, "fetch", "origin", "main")
        git(root_dir, "worktree", "add", "--detach", str(manifest_dir), "origin/main")
        run(
            [
                "node", "scripts/update-manifest.mjs",
                "--build-yaml", str(build_dir / build_yaml_rel),
                "--source-url", source_url,
                "--checksum", zip_md5,
                "--version", version,
                "--timestamp", timestamp,
            ],
            cwd=manifest_dir,
        )
        diff = run(["git", "-C", str(manifest_dir), "diff", "--quiet", "manifest.json"], check=False)
        if diff.returncode == 1:
            git(manifest_dir, "config", "user.name", "github-actions[bot]")
            git(manifest_dir, "config", "user.email", "41898282+github-actions[bot]@users.noreply.github.com")
            git(manifest_dir, "add", "manifest.json")
            git(manifest_dir, "commit", "-m", f"chore(manifest): release {slug} {version}")
            changed_files = [
                line for line in git(manifest_dir, "diff-tree", "--no-commit-id", "--name-only", "-r", "HEAD").splitlines()
                if line
            ]
            if changed_files != ["manifest.json"]:
                raise ReleaseError(
                    f"Refusing to push non-manifest changes from release workflow: {changed_files}"
                )
            push_target = os.environ.get("MANIFEST_PUSH_URL") or "origin"
            git(manifest_dir, "push", push_target, "HEAD:main")
        elif diff.returncode == 0:
            print(f"Manifest already up to date for {slug} {version}; skipping commit.")
        else:
            raise ReleaseError(f"git diff failed in manifest worktree: {diff.stderr.strip()}")
    finally:
        remove_worktree(root_dir, build_dir)
        remove_worktree(root_dir, manifest_dir)

    verify_release(repository, guid, version, tag, is_private=is_private, token=token)


def apply_plan(root_dir, plan_path, *, repository, runner_temp, is_private, token):
    try:
        raw_plan = json.loads(plan_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        raise ReleaseError(f"Failed to read release plan {plan_path}: {exc}") from exc
    plan = validate_plan(raw_plan)
    for item in plan["items"]:
        apply_item(
            root_dir,
            plan["main_sha"],
            item,
            repository=repository,
            runner_temp=runner_temp,
            is_private=is_private,
            token=token,
        )


def verify_release(
    repository,
    guid,
    version,
    tag,
    *,
    opener=None,
    is_private=None,
    token=None,
    raw_base_url="https://raw.githubusercontent.com",
    api_base_url="https://api.github.com",
):
    """Return the verified source URL and MD5, or raise on any mismatch."""
    if opener is None:
        opener = urllib.request.build_opener(SameHostAuthRedirect)
    if is_private is None:
        is_private = os.environ.get("IS_PRIVATE") == "true"
    if token is None:
        token = os.environ.get("GH_TOKEN", "")
    auth = {"Authorization": f"Bearer {token}"} if is_private and token else {}

    version_suffix = f"-v{version}"
    if not tag.endswith(version_suffix) or tag == version_suffix:
        raise ValueError(f"Tag {tag} does not match version {version}")
    slug = tag[: -len(version_suffix)]
    zip_name = f"{slug}_{version}.zip"
    expected_source_url = f"https://github.com/{repository}/releases/download/{tag}/{zip_name}"

    manifest_url = f"{raw_base_url}/{repository}/main/manifest.json"
    manifest_request = urllib.request.Request(manifest_url, headers=auth)
    manifest = parse_manifest(opener.open(manifest_request, timeout=30).read().decode("utf-8"), source=manifest_url)
    matches = [
        entry
        for plugin in manifest
        if isinstance(plugin, dict) and plugin.get("guid") == guid
        for entry in (plugin.get("versions") or [])
        if isinstance(entry, dict) and entry.get("version") == version
    ]
    if not matches:
        raise ValueError(f"Version {version} for {guid} not found in {manifest_url}")
    entry = matches[0]
    source_url = entry["sourceUrl"]
    if source_url != expected_source_url:
        raise ValueError(f"sourceUrl mismatch: {source_url} != {expected_source_url}")

    if auth:
        release_url = f"{api_base_url}/repos/{repository}/releases/tags/{tag}"
        release_request = urllib.request.Request(
            release_url, headers={**auth, "Accept": "application/vnd.github+json"}
        )
        release = json.loads(opener.open(release_request, timeout=30).read())
        asset_name = urllib.parse.urlsplit(source_url).path.rsplit("/", 1)[-1]
        assets = [asset for asset in release.get("assets", []) if asset.get("name") == asset_name]
        if not assets:
            raise ValueError(f"Asset {asset_name} not found in release {tag}")
        if assets[0]["browser_download_url"] != source_url:
            raise ValueError(f"sourceUrl mismatch: {source_url}")
        asset_request = urllib.request.Request(
            assets[0]["url"], headers={**auth, "Accept": "application/octet-stream"}
        )
    else:
        # Public verification deliberately uses the anonymous URL Jellyfin uses.
        asset_request = urllib.request.Request(source_url)

    data = opener.open(asset_request, timeout=60).read()
    actual_md5 = hashlib.md5(data).hexdigest()
    if actual_md5 != entry["checksum"]:
        raise ValueError(f"MD5 mismatch: {actual_md5} != {entry['checksum']}")
    print(f"Verified {source_url} (MD5 {actual_md5})")
    return source_url, actual_md5


def require_env(name):
    value = os.environ.get(name, "")
    if not value:
        raise ReleaseError(f"{name} is required.")
    return value


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="command", required=True)

    discover_cmd = subparsers.add_parser("discover", help="Discover releases and write a typed JSON plan.")
    discover_cmd.add_argument("--plan", type=Path, help="Output path for release-plan.json.")

    apply_cmd = subparsers.add_parser("apply", help="Apply a validated release plan.")
    apply_cmd.add_argument("--plan", type=Path, required=True, help="Path to release-plan.json.")

    verify_cmd = subparsers.add_parser("verify", help="Verify a published manifest entry and release asset.")
    verify_cmd.add_argument("repository")
    verify_cmd.add_argument("guid")
    verify_cmd.add_argument("version")
    verify_cmd.add_argument("tag")

    args = parser.parse_args(argv)
    if args.command == "discover":
        root_dir = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
        github_env = Path(require_env("GITHUB_ENV"))
        plan_path = args.plan or (Path(require_env("RUNNER_TEMP")) / "release-plan.json")
        discover_plan(root_dir, plan_path, github_env)
    elif args.command == "apply":
        root_dir = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
        repository = require_env("REPOSITORY")
        runner_temp = Path(require_env("RUNNER_TEMP"))
        token = require_env("GH_TOKEN")
        is_private = os.environ.get("IS_PRIVATE") == "true"
        apply_plan(root_dir, args.plan, repository=repository, runner_temp=runner_temp, is_private=is_private, token=token)
    elif args.command == "verify":
        verify_release(args.repository, args.guid, args.version, args.tag)


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        print(f"Error: {exc}", file=sys.stderr)
        sys.exit(1)
