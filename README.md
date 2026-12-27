# Jellyfin Plugins

A public Jellyfin plugin repository containing open-source plugins built for Jellyfin Server.

**Uzzu-TV is an independent open-source plugin. It is not affiliated with or endorsed by uzzu.tv. Users need their own uzzu.tv account and subscription.**

## Add This Repository to Jellyfin

1. Open your Jellyfin **Dashboard** → **Plugins** → **Repositories**.
2. Click **+** to add a new repository.
3. Enter:
   - **Repository Name:** `luckycadow Jellyfin Plugins` (or any label you prefer)
   - **Repository URL:**
     ```text
     https://raw.githubusercontent.com/luckycadow/jellyfin-plugins/main/manifest.json
     ```
4. Click **Save**, then open the **Catalog** tab to install available plugins.
5. Restart Jellyfin after installing or upgrading a plugin.

## Plugins

| Plugin | Category | Target Jellyfin | Documentation |
| --- | --- | --- | --- |
| **Uzzu-TV** | Live TV | 12.0.0+ | [plugins/uzzu-tv/README.md](plugins/uzzu-tv/README.md) |

## Building and Testing Locally

Requires the **.NET 10 SDK** and **Node.js 22+**.

```bash
# Run offline unit tests
dotnet test JellyfinPlugins.sln --configuration Release --nologo
node --test scripts/*.test.mjs plugins/*/tests/*.test.mjs

# Package a plugin into a deterministic versioned Jellyfin zip with checksums
./scripts/package-plugin.sh plugins/uzzu-tv
```

Packaged archives are written to `dist/` (for example `dist/uzzu-tv_1.2.0.0.zip`, along with `.md5` and `.sha256` checksum files).

## Release Process

Releases are driven by tags named `<plugin>-v<version>`, and the tag version must match the plugin's `build.yaml`. The workflow separates build/test/package from publishing and uses deterministic archives so reruns can verify and reuse an existing release instead of overwriting it.

Before the first public release:

1. In **Settings → Environments**, create or open the `release` environment and configure **required reviewers**. Publishing and manifest updates wait for this approval.
2. After the repository becomes public, enable **Secret Scanning** and **Push Protection**.
3. Protect `main` and require CI for human changes. Because the release workflow pushes `manifest.json`, a ruleset must give the GitHub Actions bot an appropriate bypass (or an equivalent manifest-update flow must be used) without weakening human review requirements.

After the source and `build.yaml` version have been reviewed and merged to `main`, a maintainer can create and push the matching tag:

```bash
git tag uzzu-tv-v1.2.0.0 origin/main
git push origin uzzu-tv-v1.2.0.0
```

The workflow then builds and tests, waits at the `release` environment gate, publishes or resumes the GitHub Release, updates `manifest.json`, and verifies the public manifest and downloaded package checksums/layout.

## Security

See [SECURITY.md](SECURITY.md) for private vulnerability reporting and mandatory redaction guidance. Never include credentials, personal playlist/stream URLs, cookies, tokens, or full logs in public issues.

## Repository Layout

- `manifest.json` — Jellyfin plugin repository manifest updated on each release
- `plugins/<plugin-slug>/` — individual plugin source, `build.yaml`, documentation, and tests
- `scripts/` — packaging and manifest automation
- `.github/workflows/` — SHA-pinned CI and release workflows

## License

Licensed under the [GNU General Public License v3.0 or later](LICENSE) (`GPL-3.0-or-later`).
