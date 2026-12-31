#!/usr/bin/env python3
# Copyright (C) 2026 Eric Cadow
# SPDX-License-Identifier: GPL-3.0-or-later
"""Local regression tests for scripts/release.py; no network or real releases."""

import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock
import urllib.error

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT / "scripts"))
import release  # noqa: E402

GUID = "0fefac4e-f8fa-4970-99db-7532f1ca99c0"
OTHER_GUID = "11111111-2222-3333-4444-555555555555"

FAKE_GH = r'''#!/usr/bin/python3
import json, os, pathlib, subprocess, sys

args = sys.argv[1:]
state_path = pathlib.Path(os.environ["MOCK_STATE"])
state = json.loads(state_path.read_text())
work = os.environ["TEST_WORK"]

def save():
    state_path.write_text(json.dumps(state))

def run(command):
    subprocess.run(command, check=True, stdout=subprocess.DEVNULL)

if len(args) < 2 or args[0] != "release":
    raise SystemExit(2)
command = args[1]
if command == "list":
    if os.environ.get("GH_LIST_FAIL"):
        sys.stderr.write(os.environ.get("GH_LIST_ERROR", "HTTP 502: Bad Gateway") + "\n")
        raise SystemExit(1)
    if "GH_LIST_OUTPUT" in os.environ:
        sys.stdout.write(os.environ["GH_LIST_OUTPUT"])
        raise SystemExit(0)
    print(json.dumps([
        {"tagName": tag, "isDraft": release_info["draft"]}
        for tag, release_info in state["releases"].items()
    ]))
    raise SystemExit(0)
tag = args[2]
release_info = state["releases"].get(tag)
if command == "view":
    if "GH_VIEW_ERROR" in os.environ:
        sys.stderr.write(os.environ["GH_VIEW_ERROR"] + "\n")
        raise SystemExit(1)
    if "GH_VIEW_OUTPUT" in os.environ:
        sys.stdout.write(os.environ["GH_VIEW_OUTPUT"])
        raise SystemExit(0)
    if release_info is None:
        sys.stderr.write("release not found\n")
        raise SystemExit(1)
    print(json.dumps({"isDraft": release_info["draft"], "targetCommitish": release_info["target"]}))
elif command == "create":
    if release_info is not None:
        raise SystemExit("release already exists")
    if "--verify-tag" in args:
        target = subprocess.check_output(
            ["git", "-C", work, "rev-parse", f"{tag}^{{commit}}"], text=True
        ).strip()
    else:
        target = args[args.index("--target") + 1]
    state["releases"][tag] = {"draft": True, "target": target, "asset": None}
    save()
elif command == "upload":
    if release_info is None or not release_info["draft"]:
        raise SystemExit("refusing to overwrite a published or missing release")
    if release_info["asset"] is not None and "--clobber" not in args:
        raise SystemExit("asset already exists")
    release_info["asset"] = pathlib.Path(args[3]).read_bytes().hex()
    save()
elif command == "edit":
    if release_info is None:
        raise SystemExit(1)
    release_info["draft"] = False
    existing = subprocess.run(
        ["git", "-C", work, "ls-remote", "--tags", "origin", f"refs/tags/{tag}"],
        text=True, capture_output=True, check=True,
    ).stdout
    if not existing:
        run(["git", "-C", work, "tag", tag, release_info["target"]])
        run(["git", "-C", work, "push", "origin", f"refs/tags/{tag}"])
    save()
    if os.environ.get("ADVANCE_ON_PUBLISH") and not state.get("advanced"):
        human = os.environ["ADVANCE_ON_PUBLISH"]
        run(["git", "-C", human, "checkout", "main"])
        pathlib.Path(human, "human.txt").write_text("main advanced after publication\n")
        run(["git", "-C", human, "add", "human.txt"])
        run(["git", "-C", human, "commit", "-m", "Human advance after publish"])
        run(["git", "-C", human, "push", "origin", "main"])
        state["advanced"] = True
        save()
elif command == "download":
    if release_info is None or release_info["draft"] or release_info["asset"] is None:
        raise SystemExit(1)
    destination = pathlib.Path(args[args.index("--dir") + 1])
    name = args[args.index("--pattern") + 1]
    destination.mkdir(parents=True, exist_ok=True)
    (destination / name).write_bytes(bytes.fromhex(release_info["asset"]))
else:
    raise SystemExit(2)
'''

FAKE_PACKAGE = r'''#!/usr/bin/env bash
set -euo pipefail
ROOT_DIR="$(git rev-parse --show-toplevel)"
PLUGIN_DIR="$1"
VERSION_ARG="$2"
SLUG="$(basename "$PLUGIN_DIR")"
VERSION="$(awk -F'"' '/^version:/ {print $2}' "$PLUGIN_DIR/build.yaml")"
[[ "$VERSION" == "$VERSION_ARG" ]]
SHA="$(git rev-parse HEAD)"
EPOCH="${SOURCE_DATE_EPOCH:?}"
echo "$SLUG $SHA $EPOCH" >> "$BUILD_LOG"
mkdir -p "$ROOT_DIR/dist"
/usr/bin/python3 - "$ROOT_DIR" "$SLUG" "$VERSION" "$SHA" "$EPOCH" <<'PY'
import datetime, hashlib, json, pathlib, sys, zipfile
root, slug, version, sha, epoch = sys.argv[1:]
epoch = int(epoch)
timestamp = datetime.datetime.fromtimestamp(epoch, datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
path = pathlib.Path(root, "dist", f"{slug}_{version}.zip")
date_time = datetime.datetime.fromtimestamp(epoch, datetime.timezone.utc).timetuple()[:6]
with zipfile.ZipFile(path, "w") as archive:
    for name, content in [("meta.json", json.dumps({"version": version, "timestamp": timestamp})), (f"{slug}.dll", sha)]:
        info = zipfile.ZipInfo(name, date_time=date_time)
        info.external_attr = 0o100644 << 16
        archive.writestr(info, content)
data = path.read_bytes()
pathlib.Path(str(path) + ".md5").write_text(hashlib.md5(data).hexdigest() + "\n")
pathlib.Path(str(path) + ".sha256").write_text(hashlib.sha256(data).hexdigest() + "  " + path.name + "\n")
PY
'''


def git(repo, *args, check=True):
    return subprocess.run(
        ["git", "-C", str(repo), *args], text=True, capture_output=True, check=check
    ).stdout.strip()


class ReleaseWorkflowTest(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.origin = self.root / "origin.git"
        self.work = self.root / "work"
        self.runner = self.root / "runner"
        self.mock_bin = self.root / "bin"
        self.state = self.root / "state.json"
        self.build_log = self.root / "builds.log"
        self.verify_calls = []
        self.runner.mkdir()
        self.mock_bin.mkdir()
        subprocess.run(["git", "init", "--bare", str(self.origin)], check=True, capture_output=True)
        subprocess.run(["git", "init", str(self.work)], check=True, capture_output=True)
        git(self.work, "config", "user.name", "Test")
        git(self.work, "config", "user.email", "test@example.invalid")
        self.add_plugin("uzzu-tv", "0.1.0.0", GUID)
        self.copy_scripts()
        (self.work / "manifest.json").write_text("[]\n")
        git(self.work, "add", ".")
        git(self.work, "commit", "-m", "Initial fixture")
        git(self.work, "branch", "-M", "main")
        git(self.work, "remote", "add", "origin", str(self.origin))
        git(self.work, "push", "-u", "origin", "main")
        subprocess.run(
            ["git", "--git-dir", str(self.origin), "symbolic-ref", "HEAD", "refs/heads/main"],
            check=True,
        )
        self.human = self.root / "human"
        subprocess.run(["git", "clone", str(self.origin), str(self.human)], check=True, capture_output=True)
        git(self.human, "config", "user.name", "Human")
        git(self.human, "config", "user.email", "human@example.invalid")
        self.main_sha = git(self.work, "rev-parse", "HEAD")
        self.state.write_text(json.dumps({"releases": {}}))
        self.write_executable(self.mock_bin / "gh", FAKE_GH)

    def tearDown(self):
        self.temp.cleanup()

    @staticmethod
    def write_executable(path, content):
        path.write_text(content)
        path.chmod(0o755)

    def copy_scripts(self):
        scripts = self.work / "scripts"
        scripts.mkdir(exist_ok=True)
        for name in ("build-yaml.mjs", "update-manifest.mjs", "release-notes.mjs", "release.py"):
            source = REPO_ROOT / "scripts" / name
            destination = scripts / name
            destination.write_bytes(source.read_bytes())
            destination.chmod(source.stat().st_mode)
        self.write_executable(scripts / "package-plugin.sh", FAKE_PACKAGE)

    def add_plugin(self, slug, version, guid):
        plugin = self.work / "plugins" / slug
        plugin.mkdir(parents=True, exist_ok=True)
        (plugin / "build.yaml").write_text(
            f'''name: "{slug}"\nguid: "{guid}"\nversion: "{version}"\n'''
            f'''targetAbi: "12.0.0.0"\nowner: "Eric Cadow"\ncategory: "Live TV"\n'''
            f'''description: "Test plugin"\noverview: "Test plugin"\n'''
            f'''changelog: >\n  {version}: Test release.\nartifacts:\n  - "{slug}.dll"\n'''
        )

    def item(self, slug="uzzu-tv", version="0.1.0.0", guid=GUID, pending=True):
        return {"slug": slug, "version": version, "guid": guid, "tag": f"{slug}-v{version}", "pending": pending}

    def environment(self, **extra):
        env = os.environ.copy()
        env.update(
            PATH=f"{self.mock_bin}:{env['PATH']}",
            REPOSITORY="test/repo",
            RUNNER_TEMP=str(self.runner),
            GH_TOKEN="test-token",
            IS_PRIVATE="false",
            TEST_WORK=str(self.work),
            MOCK_STATE=str(self.state),
            BUILD_LOG=str(self.build_log),
        )
        env.update(extra)
        return env

    def run_cli(self, args, env=None, check=True):
        return subprocess.run(
            ["python3", str(self.work / "scripts" / "release.py"), *args],
            cwd=self.work,
            env=env or self.environment(),
            text=True,
            capture_output=True,
            check=check,
        )

    def write_plan(self, items, main_sha=None):
        plan_path = self.runner / "release-plan.json"
        plan_path.write_text(json.dumps({"main_sha": main_sha or self.main_sha, "items": items}))
        return plan_path

    def apply_plan(self, plan_path, env=None, fail_verification_once=False):
        env = env or self.environment()
        marker = Path(f"{self.state}.verification-failed")

        def fake_verify(repository, guid, version, tag, **_kwargs):
            self.verify_calls.append((repository, guid, version, tag))
            if fail_verification_once and not marker.exists():
                marker.write_text("1")
                raise RuntimeError("simulated verification failure")
            return f"https://github.com/{repository}/releases/download/{tag}/{tag}.zip", "0" * 32

        with (
            mock.patch.dict(os.environ, env, clear=True),
            mock.patch.object(release, "verify_release", side_effect=fake_verify),
        ):
            release.apply_plan(
                self.work,
                plan_path,
                repository=env["REPOSITORY"],
                runner_temp=Path(env["RUNNER_TEMP"]),
                is_private=env.get("IS_PRIVATE") == "true",
                token=env["GH_TOKEN"],
            )

    def discover(self, env=None):
        github_env = self.root / "github.env"
        github_env.write_text("")
        plan_path = self.runner / "release-plan.json"
        if plan_path.exists():
            plan_path.unlink()
        env = env or self.environment()
        env["GITHUB_ENV"] = str(github_env)
        self.run_cli(["discover", "--plan", str(plan_path)], env=env)
        flags = dict(
            line.split("=", 1)
            for line in github_env.read_text().splitlines()
            if "=" in line
        )
        return json.loads(plan_path.read_text()), flags, plan_path

    def builds(self):
        return self.build_log.read_text().splitlines() if self.build_log.exists() else []

    def bump_uzzu_version(self, version):
        git(self.work, "pull", "--ff-only", "origin", "main")
        self.add_plugin("uzzu-tv", version, GUID)
        git(self.work, "add", "plugins/uzzu-tv/build.yaml")
        git(self.work, "commit", "-m", f"Bump Uzzu-TV to {version}")
        git(self.work, "push", "origin", "main")
        self.main_sha = git(self.work, "rev-parse", "HEAD")

    def origin_manifest(self):
        return json.loads(git(self.work, "show", "origin/main:manifest.json"))

    def test_main_advancing_after_publish_keeps_release_commit_and_epoch(self):
        epoch = git(self.work, "show", "-s", "--format=%ct", self.main_sha)
        self.apply_plan(self.write_plan([self.item()]), env=self.environment(ADVANCE_ON_PUBLISH=str(self.human)))
        self.assertEqual(self.builds(), [f"uzzu-tv {self.main_sha} {epoch}"])
        tag_sha = git(self.work, "ls-remote", "--tags", "origin", "refs/tags/uzzu-tv-v0.1.0.0").split()[0]
        self.assertEqual(tag_sha, self.main_sha)
        self.assertNotEqual(git(self.work, "rev-parse", "origin/main"), self.main_sha)
        self.assertIn("main advanced", git(self.work, "show", "origin/main:human.txt"))
        self.assertEqual(self.origin_manifest()[0]["versions"][0]["version"], "0.1.0.0")
        self.assertEqual(git(self.work, "rev-parse", "HEAD"), self.main_sha)
        self.assertNotIn("release-build", git(self.work, "worktree", "list", "--porcelain"))

    def test_main_advancing_before_checkout_pins_triggering_commit_and_uses_origin_manifest(self):
        commit_a = self.main_sha
        epoch_a = git(self.work, "show", "-s", "--format=%ct", commit_a)

        # Advance origin/main to commit_b (bumping version to 0.2.0.0) BEFORE checkout of commit_a.
        git(self.human, "pull", "--ff-only", "origin", "main")
        (self.human / "plugins" / "uzzu-tv" / "build.yaml").write_text(
            (self.human / "plugins" / "uzzu-tv" / "build.yaml").read_text().replace("0.1.0.0", "0.2.0.0")
        )
        (self.human / "human.txt").write_text("main advanced before checkout\n")
        git(self.human, "add", ".")
        git(self.human, "commit", "-m", "Bump to 0.2.0.0 before checkout")
        git(self.human, "push", "origin", "main")
        commit_b = git(self.human, "rev-parse", "HEAD")

        # Simulate actions/checkout with ref: ${{ github.sha }} (detached at commit_a, stale local manifest []).
        checkout_a = self.root / "checkout-a"
        subprocess.run(["git", "clone", str(self.origin), str(checkout_a)], check=True, capture_output=True)
        git(checkout_a, "checkout", "--detach", commit_a)
        self.assertEqual(json.loads((checkout_a / "manifest.json").read_text()), [])

        github_env = self.root / "github-a.env"
        plan_path = self.runner / "release-plan-a.json"
        env = self.environment(GITHUB_ENV=str(github_env), TEST_WORK=str(checkout_a))
        subprocess.run(
            ["python3", str(checkout_a / "scripts" / "release.py"), "discover", "--plan", str(plan_path)],
            cwd=checkout_a,
            env=env,
            text=True,
            capture_output=True,
            check=True,
        )
        plan = json.loads(plan_path.read_text())
        flags = dict(line.split("=", 1) for line in github_env.read_text().splitlines() if "=" in line)
        self.assertEqual(plan["main_sha"], commit_a)
        self.assertNotEqual(plan["main_sha"], commit_b)
        self.assertEqual(plan["items"], [self.item(version="0.1.0.0", pending=True)])
        self.assertEqual(flags, {"HAS_ITEMS": "true", "HAS_PENDING": "true"})

        # Apply from checkout_a: builds/tags commit_a, updates manifest on top of commit_b.
        def fake_verify(repository, guid, version, tag, **_kwargs):
            self.verify_calls.append((repository, guid, version, tag))
            return f"https://github.com/{repository}/releases/download/{tag}/{tag}.zip", "0" * 32

        with (
            mock.patch.dict(os.environ, env, clear=True),
            mock.patch.object(release, "verify_release", side_effect=fake_verify),
        ):
            release.apply_plan(
                checkout_a,
                plan_path,
                repository=env["REPOSITORY"],
                runner_temp=Path(env["RUNNER_TEMP"]),
                is_private=False,
                token=env["GH_TOKEN"],
            )

        self.assertEqual(self.builds(), [f"uzzu-tv {commit_a} {epoch_a}"])
        tag_sha = git(checkout_a, "ls-remote", "--tags", "origin", "refs/tags/uzzu-tv-v0.1.0.0").split()[0]
        self.assertEqual(tag_sha, commit_a)
        self.assertIn("main advanced before checkout", git(checkout_a, "show", "origin/main:human.txt"))
        self.assertIn("0.2.0.0", git(checkout_a, "show", "origin/main:plugins/uzzu-tv/build.yaml"))
        origin_manifest = json.loads(git(checkout_a, "show", "origin/main:manifest.json"))
        self.assertEqual([v["version"] for v in origin_manifest[0]["versions"]], ["0.1.0.0"])

        # Rerun discovery on commit_a (local manifest.json is STILL []):
        # origin/main:manifest.json lists 0.1.0.0, so pending must be false (skipping .NET/tests).
        github_env.write_text("")
        plan_path.unlink()
        subprocess.run(
            ["python3", str(checkout_a / "scripts" / "release.py"), "discover", "--plan", str(plan_path)],
            cwd=checkout_a,
            env=env,
            text=True,
            capture_output=True,
            check=True,
        )
        rerun_plan = json.loads(plan_path.read_text())
        rerun_flags = dict(line.split("=", 1) for line in github_env.read_text().splitlines() if "=" in line)
        self.assertEqual(rerun_plan["main_sha"], commit_a)
        self.assertEqual(rerun_plan["items"], [self.item(version="0.1.0.0", pending=False)])
        self.assertEqual(rerun_flags, {"HAS_ITEMS": "true", "HAS_PENDING": "false"})

        with (
            mock.patch.dict(os.environ, env, clear=True),
            mock.patch.object(release, "verify_release", side_effect=fake_verify),
        ):
            release.apply_plan(
                checkout_a,
                plan_path,
                repository=env["REPOSITORY"],
                runner_temp=Path(env["RUNNER_TEMP"]),
                is_private=False,
                token=env["GH_TOKEN"],
            )
        self.assertEqual(len(self.builds()), 1, "rerun on commit_a must verify without rebuilding")
        self.assertEqual(len(self.verify_calls), 2)

    def test_failed_verification_retries_anonymously_without_rebuilding(self):
        plan_path = self.write_plan([self.item()])
        with self.assertRaisesRegex(RuntimeError, "simulated verification failure"):
            self.apply_plan(plan_path, fail_verification_once=True)
        self.assertEqual(len(self.builds()), 1)
        self.assertEqual(self.origin_manifest()[0]["versions"][0]["version"], "0.1.0.0")
        self.apply_plan(self.write_plan([self.item(pending=False)]), fail_verification_once=True)
        self.assertEqual(len(self.builds()), 1, "published/listed retry must not rebuild")
        self.assertEqual(len(self.verify_calls), 2)

        data = b"published asset"
        source_url = "https://github.com/test/repo/releases/download/uzzu-tv-v0.1.0.0/uzzu-tv_0.1.0.0.zip"
        manifest_url = "https://raw.githubusercontent.com/test/repo/main/manifest.json"
        manifest = json.dumps([{"guid": GUID, "versions": [{
            "version": "0.1.0.0", "sourceUrl": source_url,
            "checksum": hashlib.md5(data).hexdigest(),
        }]}]).encode()

        class Response:
            def __init__(self, body): self.body = body
            def read(self): return self.body

        class Opener:
            def __init__(self): self.requests = []
            def open(self, request, timeout):
                self.requests.append(request)
                if request.full_url == manifest_url:
                    return Response(manifest)
                if request.full_url == source_url and len(self.requests) == 2:
                    raise urllib.error.URLError("temporary failure")
                if request.full_url == source_url:
                    return Response(data)
                raise AssertionError(request.full_url)

        opener = Opener()
        with self.assertRaises(urllib.error.URLError):
            release.verify_release("test/repo", GUID, "0.1.0.0", "uzzu-tv-v0.1.0.0", opener=opener, is_private=False, token="unused")
        release.verify_release("test/repo", GUID, "0.1.0.0", "uzzu-tv-v0.1.0.0", opener=opener, is_private=False, token="unused")
        self.assertEqual(len(opener.requests), 4)
        self.assertTrue(all(request.get_header("Authorization") is None for request in opener.requests))

    def test_version_bump_after_failed_manifest_reconciles_old_release_first(self):
        tag = "uzzu-tv-v0.1.0.0"
        original_sha = self.main_sha
        original_epoch = git(self.work, "show", "-s", "--format=%ct", original_sha)
        marker = f"{self.state}.manifest-failed"
        hook = self.origin / "hooks" / "pre-receive"
        hook.write_text(f'''#!/usr/bin/env bash
while read -r old new ref; do
    if [[ "$ref" == "refs/heads/main" && ! -f "{marker}" ]]; then
        touch "{marker}"
        echo "simulated manifest push failure" >&2
        exit 1
    fi
done
''')
        hook.chmod(0o755)

        with self.assertRaisesRegex(release.ReleaseError, "simulated manifest push failure"):
            self.apply_plan(self.write_plan([self.item()]))
        self.assertEqual(self.origin_manifest(), [])
        old_asset = json.loads(self.state.read_text())["releases"][tag]["asset"]
        self.assertIsNotNone(old_asset)

        self.bump_uzzu_version("0.2.0.0")
        new_epoch = git(self.work, "show", "-s", "--format=%ct", self.main_sha)
        plan, flags, plan_path = self.discover()
        self.assertEqual(plan["main_sha"], self.main_sha)
        self.assertEqual(plan["items"], [self.item(), self.item(version="0.2.0.0")])
        self.assertEqual(flags, {"HAS_ITEMS": "true", "HAS_PENDING": "true"})

        self.apply_plan(plan_path)
        self.assertEqual(self.builds(), [
            f"uzzu-tv {original_sha} {original_epoch}",
            f"uzzu-tv {original_sha} {original_epoch}",
            f"uzzu-tv {self.main_sha} {new_epoch}",
        ])
        state = json.loads(self.state.read_text())
        self.assertEqual(state["releases"][tag]["asset"], old_asset)
        self.assertEqual(
            [entry["version"] for entry in self.origin_manifest()[0]["versions"]],
            ["0.2.0.0", "0.1.0.0"],
        )

    def test_version_bump_after_failed_verification_rechecks_old_listing(self):
        original_sha = self.main_sha
        original_epoch = git(self.work, "show", "-s", "--format=%ct", original_sha)
        with self.assertRaisesRegex(RuntimeError, "simulated verification failure"):
            self.apply_plan(self.write_plan([self.item()]), fail_verification_once=True)
        self.assertEqual(self.builds(), [f"uzzu-tv {original_sha} {original_epoch}"])

        self.bump_uzzu_version("0.2.0.0")
        new_epoch = git(self.work, "show", "-s", "--format=%ct", self.main_sha)
        plan, flags, plan_path = self.discover()
        self.assertEqual(plan["main_sha"], self.main_sha)
        self.assertEqual(plan["items"], [
            self.item(pending=False),
            self.item(version="0.2.0.0", pending=True),
        ])
        self.assertEqual(flags, {"HAS_ITEMS": "true", "HAS_PENDING": "true"})

        self.apply_plan(plan_path)
        self.assertEqual(self.builds(), [
            f"uzzu-tv {original_sha} {original_epoch}",
            f"uzzu-tv {self.main_sha} {new_epoch}",
        ])
        self.assertEqual(
            [entry["version"] for entry in self.origin_manifest()[0]["versions"]],
            ["0.2.0.0", "0.1.0.0"],
        )
        self.assertEqual(len(self.verify_calls), 3)
        self.assertEqual(self.verify_calls[1][3], "uzzu-tv-v0.1.0.0")

    def test_discover_typed_plan_orders_multiple_earlier_releases_numerically(self):
        # Simulate 0.2.0.0 and 0.10.0.0 already published & listed, and 0.11.0.0 pending.
        self.add_plugin("uzzu-tv", "0.2.0.0", GUID)
        git(self.work, "add", "plugins/uzzu-tv/build.yaml")
        git(self.work, "commit", "-m", "v0.2.0.0")
        sha_02 = git(self.work, "rev-parse", "HEAD")
        git(self.work, "tag", "uzzu-tv-v0.2.0.0", sha_02)

        self.add_plugin("uzzu-tv", "0.10.0.0", GUID)
        git(self.work, "add", "plugins/uzzu-tv/build.yaml")
        git(self.work, "commit", "-m", "v0.10.0.0")
        sha_10 = git(self.work, "rev-parse", "HEAD")
        git(self.work, "tag", "uzzu-tv-v0.10.0.0", sha_10)

        self.add_plugin("uzzu-tv", "0.11.0.0", GUID)
        (self.work / "manifest.json").write_text(json.dumps([
            {"guid": GUID, "versions": [{"version": "0.10.0.0"}, {"version": "0.2.0.0"}]}
        ]))
        git(self.work, "add", "plugins/uzzu-tv/build.yaml", "manifest.json")
        git(self.work, "commit", "-m", "v0.11.0.0")
        git(self.work, "push", "origin", "main", "--tags")
        self.main_sha = git(self.work, "rev-parse", "HEAD")
        self.state.write_text(json.dumps({"releases": {
            "uzzu-tv-v0.10.0.0": {"draft": False, "target": sha_10, "asset": "00"},
            "uzzu-tv-v0.2.0.0": {"draft": False, "target": sha_02, "asset": "00"},
        }}))

        plan, flags, _ = self.discover()
        self.assertEqual(plan["main_sha"], self.main_sha)
        self.assertEqual(plan["items"], [
            self.item(version="0.2.0.0", pending=False),
            self.item(version="0.10.0.0", pending=False),
            self.item(version="0.11.0.0", pending=True),
        ])
        self.assertEqual(flags, {"HAS_ITEMS": "true", "HAS_PENDING": "true"})

        # When all published releases are listed, HAS_PENDING must be false while HAS_ITEMS is true.
        (self.work / "manifest.json").write_text(json.dumps([
            {"guid": GUID, "versions": [{"version": "0.11.0.0"}, {"version": "0.10.0.0"}, {"version": "0.2.0.0"}]}
        ]))
        git(self.work, "add", "manifest.json")
        git(self.work, "commit", "-m", "list 0.11.0.0")
        git(self.work, "push", "origin", "main")
        self.main_sha = git(self.work, "rev-parse", "HEAD")
        state = json.loads(self.state.read_text())
        state["releases"]["uzzu-tv-v0.11.0.0"] = {"draft": False, "target": self.main_sha, "asset": "00"}
        self.state.write_text(json.dumps(state))
        plan, flags, _ = self.discover()
        self.assertEqual(flags, {"HAS_ITEMS": "true", "HAS_PENDING": "false"})
        self.assertTrue(all(not item["pending"] for item in plan["items"]))

    def test_apply_fails_closed_when_verification_only_item_drifts(self):
        # Planned as pending=False, but release is no longer published+listed by apply time.
        plan_path = self.write_plan([self.item(pending=False)])
        with self.assertRaisesRegex(release.ReleaseError, "verification-only.*no longer published and listed"):
            self.apply_plan(plan_path)
        self.assertEqual(self.builds(), [])
        self.assertEqual(self.verify_calls, [])

    def test_verifier_rejects_wrong_url_before_download_even_with_matching_bytes(self):
        data = b"published asset"
        wrong_url = "https://example.com/uzzu-tv_0.1.0.0.zip"
        manifest_url = "https://raw.githubusercontent.com/test/repo/main/manifest.json"
        manifest = json.dumps([{"guid": GUID, "versions": [{
            "version": "0.1.0.0", "sourceUrl": wrong_url,
            "checksum": hashlib.md5(data).hexdigest(),
        }]}]).encode()

        class Response:
            def read(self):
                return manifest

        class Opener:
            def __init__(self):
                self.requests = []

            def open(self, request, timeout):
                self.requests.append(request)
                if request.full_url == manifest_url:
                    return Response()
                raise AssertionError(f"unexpected asset request: {request.full_url}")

        opener = Opener()
        with self.assertRaisesRegex(ValueError, "sourceUrl mismatch"):
            release.verify_release(
                "test/repo", GUID, "0.1.0.0", "uzzu-tv-v0.1.0.0",
                opener=opener, is_private=False, token="unused",
            )
        self.assertEqual(len(opener.requests), 1)
        self.assertIsNone(opener.requests[0].get_header("Authorization"))

    def test_multiple_plugins_isolate_builds_when_main_advances(self):
        self.add_plugin("other", "0.2.0.0", OTHER_GUID)
        git(self.work, "add", ".")
        git(self.work, "commit", "-m", "Add second plugin")
        git(self.work, "push", "origin", "main")
        git(self.human, "fetch", "origin", "main")
        git(self.human, "reset", "--hard", "origin/main")
        self.main_sha = git(self.work, "rev-parse", "HEAD")
        epoch = git(self.work, "show", "-s", "--format=%ct", self.main_sha)
        env = self.environment(ADVANCE_ON_PUBLISH=str(self.human))
        self.apply_plan(
            self.write_plan([self.item(), self.item("other", "0.2.0.0", OTHER_GUID)]),
            env=env,
        )
        self.assertEqual(self.builds(), [
            f"uzzu-tv {self.main_sha} {epoch}",
            f"other {self.main_sha} {epoch}",
        ])
        manifest = self.origin_manifest()
        self.assertEqual({plugin["guid"] for plugin in manifest}, {GUID, OTHER_GUID})
        self.assertIn("main advanced", git(self.work, "show", "origin/main:human.txt"))
        self.assertEqual(git(self.work, "rev-parse", "HEAD"), self.main_sha)

    def test_existing_tag_uses_orchestrator_build_yaml_parser_at_tag_commit(self):
        tag = "uzzu-tv-v0.1.0.0"
        tagged_sha = self.main_sha
        tagged_epoch = git(self.work, "show", "-s", "--format=%ct", tagged_sha)
        # Strip CLI mode from the historical commit's build-yaml.mjs (keeping ESM exports
        # intact for release-notes.mjs) to prove apply parses build.yaml via ROOT_DIR/scripts/build-yaml.mjs.
        parser_src = (REPO_ROOT / "scripts" / "build-yaml.mjs").read_text(encoding="utf-8")
        marker = "if (process.argv[1]"
        self.assertIn(marker, parser_src)
        (self.work / "scripts" / "build-yaml.mjs").write_text(
            parser_src.split(marker, 1)[0] + "// CLI mode intentionally absent in historical tag\n",
            encoding="utf-8",
        )
        git(self.work, "add", "scripts/build-yaml.mjs")
        git(self.work, "commit", "-m", "Tag with broken historical build-yaml.mjs")
        tagged_sha = git(self.work, "rev-parse", "HEAD")
        tagged_epoch = git(self.work, "show", "-s", "--format=%ct", tagged_sha)
        git(self.work, "tag", tag, tagged_sha)
        git(self.work, "push", "origin", f"refs/tags/{tag}")

        (self.work / "scripts" / "build-yaml.mjs").write_bytes((REPO_ROOT / "scripts" / "build-yaml.mjs").read_bytes())
        (self.work / "newer.txt").write_text("newer main must not enter this package\n")
        git(self.work, "add", "scripts/build-yaml.mjs", "newer.txt")
        git(self.work, "commit", "-m", "Restore parser and advance main before release")
        git(self.work, "push", "origin", "main")
        self.main_sha = git(self.work, "rev-parse", "HEAD")
        self.apply_plan(self.write_plan([self.item()]))
        self.assertEqual(self.builds(), [f"uzzu-tv {tagged_sha} {tagged_epoch}"])
        remote_tag = git(self.work, "ls-remote", "--tags", "origin", f"refs/tags/{tag}").split()[0]
        self.assertEqual(remote_tag, tagged_sha)

    def test_published_unlisted_resume_rebuilds_tagged_commit_and_preserves_asset(self):
        tag = "uzzu-tv-v0.1.0.0"
        tagged_sha = self.main_sha
        epoch = git(self.work, "show", "-s", "--format=%ct", tagged_sha)
        subprocess.run(
            ["./scripts/package-plugin.sh", "plugins/uzzu-tv", "0.1.0.0"],
            cwd=self.work,
            env=self.environment(SOURCE_DATE_EPOCH=epoch),
            check=True, capture_output=True,
        )
        asset = (self.work / "dist" / "uzzu-tv_0.1.0.0.zip").read_bytes()
        git(self.work, "tag", tag, tagged_sha)
        git(self.work, "push", "origin", f"refs/tags/{tag}")
        self.state.write_text(json.dumps({"releases": {
            tag: {"draft": False, "target": tagged_sha, "asset": asset.hex()}
        }}))
        (self.work / "newer.txt").write_text("newer main must not enter this package\n")
        git(self.work, "add", "newer.txt")
        git(self.work, "commit", "-m", "Advance main after publication")
        git(self.work, "push", "origin", "main")
        self.main_sha = git(self.work, "rev-parse", "HEAD")
        self.build_log.write_text("")
        self.apply_plan(self.write_plan([self.item()]))
        self.assertEqual(self.builds(), [f"uzzu-tv {tagged_sha} {epoch}"])
        state = json.loads(self.state.read_text())
        self.assertEqual(state["releases"][tag]["asset"], asset.hex())
        self.assertEqual(self.origin_manifest()[0]["versions"][0]["version"], "0.1.0.0")

    def test_draft_with_full_sha_target_resumes_without_moving_tag(self):
        tag = "uzzu-tv-v0.1.0.0"
        self.state.write_text(json.dumps({"releases": {
            tag: {"draft": True, "target": self.main_sha, "asset": None}
        }}))
        self.apply_plan(self.write_plan([self.item()]))
        state = json.loads(self.state.read_text())
        self.assertFalse(state["releases"][tag]["draft"])
        remote_tag = git(self.work, "ls-remote", "--tags", "origin", f"refs/tags/{tag}").split()[0]
        self.assertEqual(remote_tag, self.main_sha)
        self.assertEqual(len(self.builds()), 1)

    def test_discover_fails_closed_on_release_list_api_failure(self):
        github_env = self.root / "github.env"
        github_env.write_text("")
        plan_path = self.runner / "release-plan.json"
        env = self.environment(
            GITHUB_ENV=str(github_env),
            GH_LIST_FAIL="1",
            GH_LIST_ERROR="HTTP 503: Service Unavailable",
        )
        result = self.run_cli(["discover", "--plan", str(plan_path)], env=env, check=False)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("HTTP 503", result.stderr)
        self.assertFalse(plan_path.exists())
        self.assertEqual(github_env.read_text(), "")
        self.assertEqual(self.builds(), [])

    def test_discover_fails_closed_on_invalid_release_inventory_payload(self):
        cases = [
            ("invalid json", "{not-json", "Invalid JSON"),
            ("non-array", "{}", "Expected JSON array"),
            ("wrong isDraft type", json.dumps([{"tagName": "uzzu-tv-v0.1.0.0", "isDraft": "false"}]), "Invalid release entry"),
            ("empty tagName", json.dumps([{"tagName": "", "isDraft": False}]), "Invalid release entry"),
            ("duplicate tagName", json.dumps([
                {"tagName": "uzzu-tv-v0.1.0.0", "isDraft": False},
                {"tagName": "uzzu-tv-v0.1.0.0", "isDraft": False},
            ]), "Duplicate release tag"),
        ]
        for label, payload, expected_error in cases:
            with self.subTest(label=label):
                github_env = self.root / "github.env"
                github_env.write_text("")
                plan_path = self.runner / "release-plan.json"
                if plan_path.exists():
                    plan_path.unlink()
                env = self.environment(GITHUB_ENV=str(github_env), GH_LIST_OUTPUT=payload)
                result = self.run_cli(["discover", "--plan", str(plan_path)], env=env, check=False)
                self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertIn(expected_error, result.stderr)
                self.assertFalse(plan_path.exists())
                self.assertEqual(github_env.read_text(), "")

    def test_discover_handles_genuine_empty_inventory(self):
        plan, flags, _ = self.discover(self.environment(GH_LIST_OUTPUT="[]\n"))
        self.assertEqual(plan["main_sha"], self.main_sha)
        self.assertEqual(plan["items"], [self.item()])
        self.assertEqual(flags, {"HAS_ITEMS": "true", "HAS_PENDING": "true"})

    def test_release_fails_closed_on_transient_release_view_error(self):
        with self.assertRaisesRegex(release.ReleaseError, "Failed to inspect release uzzu-tv-v0.1.0.0.*HTTP 502"):
            self.apply_plan(
                self.write_plan([self.item()]),
                env=self.environment(GH_VIEW_ERROR="HTTP 502: Bad Gateway"),
            )
        self.assertEqual(self.builds(), [])
        self.assertEqual(json.loads(self.state.read_text())["releases"], {})

    def test_release_fails_closed_on_invalid_release_view_payload(self):
        with self.assertRaisesRegex(release.ReleaseError, "Invalid release payload"):
            self.apply_plan(
                self.write_plan([self.item()]),
                env=self.environment(GH_VIEW_OUTPUT=json.dumps({"isDraft": "false", "targetCommitish": self.main_sha})),
            )
        self.assertEqual(self.builds(), [])

    def test_release_fails_closed_on_invalid_manifest_json(self):
        tag = "uzzu-tv-v0.1.0.0"
        self.state.write_text(json.dumps({"releases": {
            tag: {"draft": False, "target": self.main_sha, "asset": "00"}
        }}))
        (self.work / "manifest.json").write_text("{broken\n")
        git(self.work, "add", "manifest.json")
        git(self.work, "commit", "-m", "Break manifest.json")
        git(self.work, "push", "origin", "main")
        self.main_sha = git(self.work, "rev-parse", "HEAD")
        with self.assertRaisesRegex(release.ReleaseError, "Invalid JSON in origin/main:manifest.json"):
            self.apply_plan(self.write_plan([self.item()]))
        self.assertEqual(self.builds(), [])

    def test_ambiguous_draft_fails_before_build(self):
        self.state.write_text(json.dumps({"releases": {
            "uzzu-tv-v0.1.0.0": {"draft": True, "target": "main", "asset": None}
        }}))
        with self.assertRaisesRegex(release.ReleaseError, "no remote tag or immutable full-SHA target"):
            self.apply_plan(self.write_plan([self.item()]))
        self.assertEqual(self.builds(), [])

    def test_cli_exit_and_error_propagation(self):
        # apply rejects malformed plan JSON and invalid schema via CLI exit code 1.
        bad_plan = self.runner / "bad-plan.json"
        bad_plan.write_text("{not-json")
        res = self.run_cli(["apply", "--plan", str(bad_plan)], check=False)
        self.assertNotEqual(res.returncode, 0)
        self.assertIn("Failed to read release plan", res.stderr)

        bad_schema = self.runner / "bad-schema.json"
        bad_schema.write_text(json.dumps({"main_sha": "not-a-sha", "items": []}))
        res = self.run_cli(["apply", "--plan", str(bad_schema)], check=False)
        self.assertNotEqual(res.returncode, 0)
        self.assertIn("Invalid release plan main_sha", res.stderr)

        bad_item = self.runner / "bad-item.json"
        bad_item.write_text(json.dumps({
            "main_sha": self.main_sha,
            "items": [{"slug": "uzzu-tv", "version": "0.1.0.0", "guid": GUID, "tag": "wrong-tag", "pending": True}],
        }))
        res = self.run_cli(["apply", "--plan", str(bad_item)], check=False)
        self.assertNotEqual(res.returncode, 0)
        self.assertIn("Invalid release plan tag", res.stderr)

        # discover propagates missing GITHUB_ENV cleanly.
        env_no_gh = self.environment()
        env_no_gh.pop("GITHUB_ENV", None)
        res = self.run_cli(["discover", "--plan", str(self.runner / "out.json")], env=env_no_gh, check=False)
        self.assertNotEqual(res.returncode, 0)
        self.assertIn("GITHUB_ENV is required", res.stderr)

        # verify propagates ValueError via CLI exit code 1 without network access.
        with mock.patch.object(release.urllib.request, "build_opener") as build_opener:
            fake_opener = mock.Mock()
            fake_opener.open.return_value.read.return_value = json.dumps([
                {"guid": GUID, "versions": [{"version": "0.1.0.0", "sourceUrl": "https://example.com/bad.zip", "checksum": "0" * 32}]}
            ]).encode()
            build_opener.return_value = fake_opener
            with self.assertRaisesRegex(ValueError, "sourceUrl mismatch"):
                release.main(["verify", "test/repo", GUID, "0.1.0.0", "uzzu-tv-v0.1.0.0"])
        res = self.run_cli(["verify", "test/repo", GUID, "0.1.0.0", "wrong-tag"], check=False)
        self.assertNotEqual(res.returncode, 0)
        self.assertIn("Tag wrong-tag does not match version 0.1.0.0", res.stderr)


    def test_manifest_push_uses_manifest_push_url_override(self):
        # Mirror origin to a second bare repo and verify MANIFEST_PUSH_URL pushes there
        # instead of origin, touching only manifest.json.
        alt_remote = self.root / "alt-remote.git"
        release.run(["git", "clone", "--bare", str(self.origin), str(alt_remote)])
        plan = self.write_plan([self.item()])
        self.apply_plan(plan, env=self.environment(MANIFEST_PUSH_URL=str(alt_remote)))

        alt_head = git(alt_remote, "rev-parse", "refs/heads/main")
        origin_head = git(self.origin, "rev-parse", "refs/heads/main")
        self.assertNotEqual(alt_head, origin_head)
        changed = git(alt_remote, "diff-tree", "--no-commit-id", "--name-only", "-r", alt_head).splitlines()
        self.assertEqual(changed, ["manifest.json"])
        pushed_manifest = json.loads(git(alt_remote, "show", f"{alt_head}:manifest.json"))
        self.assertEqual(pushed_manifest[0]["versions"][0]["version"], "0.1.0.0")


if __name__ == "__main__":
    unittest.main(verbosity=2)
