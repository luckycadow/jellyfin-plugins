# Jellyfin Plugins

Open-source plugins for Jellyfin Server.

**Uzzu-TV is an independent open-source plugin. It is not affiliated with or endorsed by uzzu.tv. Users need their own uzzu.tv account and subscription.**

## Add This Repository to Jellyfin

1. Open your Jellyfin **Dashboard** → **Plugins** → **Repositories**.
2. Click **+** and enter:
   - **Repository Name:** `luckycadow Jellyfin Plugins` (or any label you prefer)
   - **Repository URL:**
     ```text
     https://raw.githubusercontent.com/luckycadow/jellyfin-plugins/main/manifest.json
     ```
3. Click **Save**, then install plugins from the **Catalog** tab.
4. Restart Jellyfin after installing or upgrading a plugin.

## Plugins

| Plugin | Category | Target Jellyfin | Documentation |
| --- | --- | --- | --- |
| **Uzzu-TV** | Live TV | 12.0.0+ | [plugins/uzzu-tv/README.md](plugins/uzzu-tv/README.md) |

## Building and Testing Locally

Requires the **.NET 10 SDK**, **Node.js 22+**, and **Python 3**.

```bash
# Run offline tests
dotnet test JellyfinPlugins.sln --configuration Release --nologo
node --test scripts/*.test.mjs plugins/*/tests/*.test.mjs
python3 scripts/release-workflow.test.py

# Package a plugin into a deterministic zip with checksums
./scripts/package-plugin.sh plugins/uzzu-tv
```

Packaged archives and checksums (`.md5`, `.sha256`) are written to `dist/`.

## Releases

Releases are automated on merge to `main`: bump `version` (and matching `.csproj` versions and changelog entry) in `plugins/<slug>/build.yaml`, and [`.github/workflows/release.yml`](.github/workflows/release.yml) builds from the triggering commit, tags `<slug>-v<version>`, publishes the GitHub Release, updates `manifest.json`, and verifies the published asset anonymously. Use **Run workflow** (`workflow_dispatch` on `main`) to resume a failed run.

## Security

See [SECURITY.md](SECURITY.md) for private vulnerability reporting and redaction guidance. Never post credentials, personal playlist/stream URLs, cookies, tokens, or full logs in public issues.

## Repository Layout

- `manifest.json` — Jellyfin plugin repository manifest updated on each release
- `plugins/<slug>/` — plugin source, `build.yaml`, documentation, and tests
- `scripts/` — deterministic packaging, release CLI (`release.py`), `build.yaml` parser, release notes generator, manifest updater, and tests
- `.github/workflows/` — SHA-pinned CI and release workflows

## License

Licensed under the [GNU General Public License v3.0 or later](LICENSE) (`GPL-3.0-or-later`).
